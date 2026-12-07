#nullable enable
using System;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;

namespace MediaTools.Services.Updates;

/// <summary>SemVer 2.0；构建元数据不参与优先级，先行版数字不受 Int32 上限影响。</summary>
public sealed class SemVersion : IComparable<SemVersion>
{
    private static readonly Regex Pattern = new(@"\Av?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?\z", RegexOptions.CultureInvariant);
    public string Value { get; }
    private readonly BigInteger[] _numbers;
    private readonly string[] _prerelease;
    private SemVersion(string value, BigInteger[] numbers, string[] prerelease)
        => (Value, _numbers, _prerelease) = (value, numbers, prerelease);

    public static bool TryParse(string? text, out SemVersion? version)
    {
        version = null;
        if (text is null || text.Length > 256) return false;
        Match match = Pattern.Match(text);
        if (!match.Success) return false;
        var identifiers = match.Groups[4].Success ? match.Groups[4].Value.Split('.') : Array.Empty<string>();
        if (identifiers.Any(s => s.All(char.IsAsciiDigit) && s.Length > 1 && s[0] == '0')) return false;
        version = new(text.TrimStart('v'), Enumerable.Range(1, 3).Select(i => BigInteger.Parse(match.Groups[i].Value, CultureInfo.InvariantCulture)).ToArray(), identifiers);
        return true;
    }

    public int CompareTo(SemVersion? other)
    {
        if (other is null) return 1;
        for (int i = 0; i < 3; i++) { int result = _numbers[i].CompareTo(other._numbers[i]); if (result != 0) return result; }
        if (_prerelease.Length == 0 || other._prerelease.Length == 0)
            return _prerelease.Length == other._prerelease.Length ? 0 : _prerelease.Length == 0 ? 1 : -1;
        for (int i = 0; i < Math.Min(_prerelease.Length, other._prerelease.Length); i++)
        {
            string a = _prerelease[i], b = other._prerelease[i];
            bool an = a.All(char.IsAsciiDigit), bn = b.All(char.IsAsciiDigit);
            int result = an && bn ? BigInteger.Parse(a, CultureInfo.InvariantCulture).CompareTo(BigInteger.Parse(b, CultureInfo.InvariantCulture))
                : an != bn ? an ? -1 : 1 : string.CompareOrdinal(a, b);
            if (result != 0) return result;
        }
        return _prerelease.Length.CompareTo(other._prerelease.Length);
    }
    public override string ToString() => Value;
}
