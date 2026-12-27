#nullable enable

using System;

namespace MediaTools.Services.Updates;

public static class UpdateSchedulePolicy
{
    public const int DefaultIntervalHours = 6;
    public const int MinIntervalHours = 1;
    public const int MaxIntervalHours = 168;

    public static int NormalizeIntervalHours(int hours)
        => hours is >= MinIntervalHours and <= MaxIntervalHours ? hours : DefaultIntervalHours;

    public static TimeSpan Delay(int hours) => TimeSpan.FromHours(NormalizeIntervalHours(hours));

    public static bool ShouldShowHomeHint(UpdateState state)
        => state is UpdateState.Available or UpdateState.Downloading or UpdateState.ReadyToInstall;
}
