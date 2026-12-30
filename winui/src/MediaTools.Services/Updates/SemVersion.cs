#nullable enable
using System;

namespace MediaTools.Services.Updates;

/// <summary>SemVer 2.0；构建元数据不参与优先级，先行版数字不受 Int32 上限影响。</summary>
public sealed class SemVersion : IComparable<SemVersion>
{
    public string Value { get; }
    private SemVersion(string value) => Value = value;

    public static bool TryParse(string? text, out SemVersion? version)
    {
        version = null;
        VersionParseResult parsed = UpdatesNative.ParseVersion(text);
        if (!parsed.Valid || parsed.Value is null) return false;
        version = new(parsed.Value);
        return true;
    }

    public int CompareTo(SemVersion? other) => other is null ? 1 : UpdatesNative.CompareVersions(Value, other.Value);
    public override string ToString() => Value;
}
