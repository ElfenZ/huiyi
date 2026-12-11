namespace HuiYi;

public sealed record MeetingAudioPart(string Path, double WallOffsetSeconds);
public sealed record MergedAudioTimeline(IReadOnlyList<double> Offsets, double DurationSeconds);

/// A platform encoder writes a staged AAC archive and reports the exact stitched time axis.
public interface IMeetingAudioMerger
{
    MergedAudioTimeline Merge(IReadOnlyList<MeetingAudioPart> parts, string stagedM4aPath);
}

public enum MergeAudioStatus { Omitted, Included, Missing, Failed }
