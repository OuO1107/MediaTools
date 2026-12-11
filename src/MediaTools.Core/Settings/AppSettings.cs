using System.Runtime.Serialization;

namespace MediaTools.Core.Settings
{
    [DataContract]
    public class StartupOptions
    {
        [DataMember] public bool StartWithWindows { get; set; }
        [DataMember] public bool StartMinimized { get; set; }
        [DataMember] public bool MinimizeToTrayOnClose { get; set; } = true;
    }

    [DataContract]
    public class ToolOptions
    {
        [DataMember] public string PythonPath { get; set; } = string.Empty;
        [DataMember] public string FfprobePath { get; set; } = string.Empty;
        [DataMember] public string FfmpegPath { get; set; } = string.Empty;
    }

    [DataContract]
    public class SorterOptions
    {
        [DataMember] public string LastRoot { get; set; } = string.Empty;
        [DataMember] public string LastManifestPath { get; set; } = string.Empty;
        [DataMember] public int OrientationMode { get; set; }
        [DataMember] public int GroupMode { get; set; }
        [DataMember] public int Workers { get; set; } = 32;
        [DataMember] public int AccurateSamples { get; set; } = 5;
        [DataMember] public bool DeleteOriginalsAfterVerify { get; set; }
        [DataMember] public bool DryRun { get; set; }
        [DataMember] public bool FixWrongRotation { get; set; }
        [DataMember] public string OnnxModelPath { get; set; } = string.Empty;
        [DataMember] public string FfmpegPath { get; set; } = string.Empty;
        [DataMember] public bool EnableDirectMl { get; set; } = true;
    }

    [DataContract]
    public class ResolveOptions
    {
        [DataMember] public string DraftRoot { get; set; } = string.Empty;
        [DataMember] public int TimecodeMode { get; set; }
        [DataMember] public string OutputDirectory { get; set; } = string.Empty;
        [DataMember] public bool OpenOutputAfterConvert { get; set; } = true;
    }
}
