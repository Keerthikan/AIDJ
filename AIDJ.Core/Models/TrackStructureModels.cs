using System.Collections.Generic;

public enum TrackSectionType
{
    Intro,
    Chorus,
    Drop,
    Verse,
    Breakdown,
    Bridge,
    Outro
}

public class LyricLine
{
    public double Start { get; set; }
    public double End { get; set; }
    public string Text { get; set; }
    public bool IsHook { get; set; }
    public string Source { get; set; } // "LRCLIB", "LRCLIB+Aligned", "Whisper"
}

public class TrackSection
{
    public TrackSectionType Type { get; set; }
    public string Label { get; set; }
    public double Start { get; set; }
    public double End { get; set; }
    public float AvgEnergy { get; set; }
    public float AvgBass { get; set; }
    public bool HasVocals { get; set; }
}

public class MixCandidatePoint
{
    public double Time { get; set; }
    public string Reason { get; set; }
    public float Score { get; set; } // 0..1 quality score for DJ mixing
}
