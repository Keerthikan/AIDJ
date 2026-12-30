using System;
using System.Collections.Generic;
using System.Linq;
using ManagedBass;
using ManagedBass.Fx;

namespace AIDJ.Core.Services
{
    public class DjEngine
    {
        private readonly List<TrackData> _library;
        private readonly TransitionService _transitionService;
        private readonly ITransitionPlanner _planner;
        private readonly DjContext _context;

        public TrackData CurrentTrack { get; private set; }
        public TrackData NextTrack { get; private set; }
        public TrackData LastOutgoingTrack { get; private set; }
        public TrackData LastIncomingTrack { get; private set; }
        public TransitionSpec PlannedTransition { get; private set; }
        public int CurrentHandle { get; private set; }
        public int NextHandle { get; private set; }

        public DjEngine(List<TrackData> library, TransitionService transitionService, ITransitionPlanner planner)
        {
            _library = library ?? throw new ArgumentNullException(nameof(library));
            _transitionService = transitionService ?? throw new ArgumentNullException(nameof(transitionService));
            _planner = planner ?? throw new ArgumentNullException(nameof(planner));
            _context = new DjContext();
        }

        private static int CreateTempoCapableStream(string path)
        {
            int decodeHandle = Bass.CreateStream(path, 0, 0, BassFlags.Decode);
            if (decodeHandle == 0)
                return 0;

            int tempoHandle = BassFx.TempoCreate(decodeHandle, BassFlags.FxFreeSource);
            if (tempoHandle != 0)
                return tempoHandle;

            // Fallback hvis TempoCreate fejler på et eksotisk format
            Bass.StreamFree(decodeHandle);
            return Bass.CreateStream(path, 0, 0, BassFlags.Default);
        }

        /// <summary>
        /// Choose the first track (slowest BPM), remove it from the library and start playback.
        /// </summary>
        public bool InitializeFirstTrack()
        {
            if (_library.Count == 0)
                return false;

            CurrentTrack = _library.OrderBy(t => t.Bpm).First();
            _library.Remove(CurrentTrack);

            CurrentHandle = CreateTempoCapableStream(CurrentTrack.Path);
            if (CurrentHandle == 0)
                return false;

            Bass.ChannelPlay(CurrentHandle);
            return true;
        }

        /// <summary>
        /// Choose the next track based on TrackSelector (harmony, BPM, energy) and pre-plan the transition
        /// so we know the exact StartOffsetA before we reach MixOutPoint.
        /// </summary>
        public void SelectNextTrack()
        {
            if (_library.Count == 0 || CurrentTrack == null)
            {
                NextTrack = null;
                PlannedTransition = null;
                return;
            }

            _context.TargetEnergy = CurrentTrack.Energy;
            NextTrack = TrackSelector.ChooseNext(_library, CurrentTrack, _context);

            if (NextTrack != null)
            {
                var ctx = new TransitionContext
                {
                    Current = CurrentTrack,
                    Next = NextTrack,
                    CurrentEnergy = CurrentTrack.Energy,
                    TargetEnergy = NextTrack.Energy,
                    Intensity = 0.7f,
                    PreferredDurationSeconds = 8.0
                };
                PlannedTransition = _planner.Plan(ctx);
            }
            else
            {
                PlannedTransition = null;
            }
        }

        /// <summary>
        /// Forbered transition ved at oprette næste stream (med BassFx Tempo-support) og returnere planen.
        /// </summary>
        public TransitionSpec PrepareTransition()
        {
            if (CurrentTrack == null || NextTrack == null)
                return null;

            NextHandle = CreateTempoCapableStream(NextTrack.Path);
            if (NextHandle == 0)
                return null;

            if (PlannedTransition == null)
            {
                var ctx = new TransitionContext
                {
                    Current = CurrentTrack,
                    Next = NextTrack,
                    CurrentEnergy = CurrentTrack.Energy,
                    TargetEnergy = NextTrack.Energy,
                    Intensity = 0.7f,
                    PreferredDurationSeconds = 8.0
                };
                PlannedTransition = _planner.Plan(ctx);
            }

            return PlannedTransition;
        }

        /// <summary>
        /// After a transition has finished and the old song has faded out, move focus to the next track.
        /// </summary>
        public void AdvanceAfterTransition()
        {
            LastOutgoingTrack = CurrentTrack;
            LastIncomingTrack = NextTrack;

            CurrentTrack = NextTrack;
            CurrentHandle = NextHandle;

            if (NextTrack != null)
            {
                _library.Remove(NextTrack);
            }

            NextTrack = null;
            NextHandle = 0;
            PlannedTransition = null;
        }

        /// <summary>
        /// Jump to a position before the planned transition start (StartOffsetA) or MixOutPoint.
        /// </summary>
        public void JumpToPreMixOut(double secondsBefore)
        {
            if (CurrentTrack == null || CurrentHandle == 0)
                return;

            double anchor = PlannedTransition?.StartOffsetA ?? CurrentTrack.MixOutPoint;
            double target = Math.Max(0, anchor - secondsBefore);
            long bytes = Bass.ChannelSeconds2Bytes(CurrentHandle, target);
            Bass.ChannelSetPosition(CurrentHandle, bytes);
        }

        /// <summary>
        /// Fires a live Pioneer CDJ-style CUE button stab from NextTrack's signature hook/cue point
        /// (tempo-matched to CurrentTrack, high-passed @200Hz so kicks don't clash) for ~1.2 beats!
        /// </summary>
        public void TriggerLiveCueStab()
        {
            if (NextTrack == null || string.IsNullOrEmpty(NextTrack.Path))
                return;

            double cueOffset = PlannedTransition?.CueTriggersB?.FirstOrDefault()?.CueOffsetBSeconds
                               ?? NextTrack.Lyrics?.FirstOrDefault(l => l.IsHook)?.Start
                               ?? PlannedTransition?.StartOffsetB
                               ?? NextTrack.MixInPoint;

            double beatSec = CurrentTrack != null && CurrentTrack.Bpm > 30 ? 60.0 / CurrentTrack.Bpm : 0.5;
            int holdMs = (int)Math.Clamp(beatSec * 1.2 * 1000.0, 350.0, 1100.0);
            float tempoDelta = (PlannedTransition?.Points?.FirstOrDefault()?.TempoPercentB ?? 100f) - 100f;

            string path = NextTrack.Path;
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                int h = CreateTempoCapableStream(path);
                if (h == 0) return;

                try
                {
                    if (cueOffset > 0)
                        Bass.ChannelSetPosition(h, Bass.ChannelSeconds2Bytes(h, cueOffset));

                    Bass.ChannelSetAttribute(h, ChannelAttribute.Tempo, tempoDelta);
                    Bass.ChannelSetAttribute(h, ChannelAttribute.Volume, 0.85f);

                    int hp = Bass.ChannelSetFX(h, EffectType.BQF, 1);
                    if (hp != 0)
                    {
                        Bass.FXSetParameters(hp, new BQFParameters
                        {
                            lFilter = BQFType.HighPass,
                            fCenter = 220f,
                            fGain = 0f,
                            fBandwidth = 1f
                        });
                    }

                    Bass.ChannelPlay(h);
                    await System.Threading.Tasks.Task.Delay(holdMs);
                    Bass.ChannelSlideAttribute(h, ChannelAttribute.Volume, 0f, 45);
                    await System.Threading.Tasks.Task.Delay(60);
                }
                finally
                {
                    Bass.ChannelStop(h);
                    Bass.StreamFree(h);
                }
            });
        }
    }
}
