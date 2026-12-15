using System.Collections.Generic;

public class AnalysisContainer
{
    public int SchemaVersion { get; set; } = 2;
    public string Key { get; set; }
    public float Bpm { get; set; }
    public List<float[]> Map { get; set; }
    public List<LyricLine> Lyrics { get; set; } = new();
    public List<TrackSection> Sections { get; set; } = new();
    public List<MixCandidatePoint> ExitCandidates { get; set; } = new();
    public List<MixCandidatePoint> EntryCandidates { get; set; } = new();
}
