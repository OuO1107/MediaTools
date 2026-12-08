#nullable enable
using System;
using System.IO;

namespace MediaTools.WinUI.Pages;

internal static class Stage4CubeMetadata
{
    internal static string Domain(string path)
    {
        string minimum="0 0 0", maximum="1 1 1";
        try
        {
            foreach (string raw in File.ReadLines(path))
            {
                string line=raw.Trim();
                if (line.Length>0 && char.IsDigit(line[0])) break;
                if (line.StartsWith("DOMAIN_MIN ",StringComparison.OrdinalIgnoreCase)) minimum=line[11..].Trim();
                if (line.StartsWith("DOMAIN_MAX ",StringComparison.OrdinalIgnoreCase)) maximum=line[11..].Trim();
            }
            return $"DOMAIN {minimum} → {maximum}";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return "DOMAIN 未能读取"; }
    }
}
