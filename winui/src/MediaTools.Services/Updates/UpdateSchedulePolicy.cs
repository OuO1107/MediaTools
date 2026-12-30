#nullable enable

using System;

namespace MediaTools.Services.Updates;

public static class UpdateSchedulePolicy
{
    public const int DefaultIntervalHours = 6;
    public const int MinIntervalHours = 1;
    public const int MaxIntervalHours = 168;

    public static int NormalizeIntervalHours(int hours) => UpdatesNative.NormalizeIntervalHours(hours);

    public static TimeSpan Delay(int hours) => new(UpdatesNative.DelayTicks(hours));

    public static bool ShouldShowHomeHint(UpdateState state) => UpdatesNative.ShouldShowHomeHint(state.ToString());
}
