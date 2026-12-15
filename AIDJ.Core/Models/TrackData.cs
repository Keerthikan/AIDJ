using System;
using System.Collections.Generic;

public class TrackData
{
    public string Title { get; set; }
    public string Artist { get; set; }
    public string Path { get; set; }
    public float Bpm { get; set; }
    public double FirstBeatSeconds { get; set; }
    public double FirstDownbeatSeconds { get; set; }
    public TimeSpan Duration { get; set; }
    public float Energy { get; set; }
    public double MixInPoint { get; set; }
    public double MixOutPoint { get; set; }
    // SpectralMap: each entry is a float[] with N bands + last element = time in seconds
    public List<float[]> SpectralMap { get; set; }
    public string Key { get; set; } = null;

    // Structural & lyric intelligence
    public List<LyricLine> Lyrics { get; set; } = new();
    public List<TrackSection> Sections { get; set; } = new();
    public List<MixCandidatePoint> ExitCandidates { get; set; } = new();
    public List<MixCandidatePoint> EntryCandidates { get; set; } = new();
}
