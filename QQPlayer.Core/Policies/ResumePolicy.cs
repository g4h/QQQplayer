namespace QQPlayer.Core.Policies;

/// <summary>Resume rules: when to offer "continue from last position".</summary>
public static class ResumePolicy
{
    /// <summary>Ignore progress shorter than this (treated as not started).</summary>
    public const double MinResumePositionSeconds = 10.0;

    /// <summary>Skip resume when this close to the end (effectively finished).</summary>
    public const double EndToleranceSeconds = 15.0;

    /// <summary>Returns a resume point, or null when the file should start from the beginning.</summary>
    public static double? GetResumePoint(double position, double duration, bool completed)
    {
        if (completed) return null;
        if (position < MinResumePositionSeconds) return null;
        if (duration > 0 && duration - position <= EndToleranceSeconds) return null;
        return position;
    }

    /// <summary>0..1 fraction for progress badges on library cards.</summary>
    public static double GetProgressFraction(double position, double duration)
    {
        if (duration <= 0 || position <= 0) return 0;
        return Math.Clamp(position / duration, 0.0, 1.0);
    }
}
