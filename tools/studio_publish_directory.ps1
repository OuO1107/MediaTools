if (!('StudioPublishDirectory' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class StudioPublishDirectory
{
    private const uint Label = 0x10;
    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Size;
        public IntPtr Descriptor;
        public int InheritHandle;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetNamedSecurityInfo(string path, int type, uint info, IntPtr owner,
        IntPtr group, IntPtr access, IntPtr audit, out IntPtr descriptor);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptor(IntPtr descriptor,
        uint revision, uint info, out IntPtr text, IntPtr length);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string text,
        uint revision, out IntPtr descriptor, IntPtr length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectory(string path, ref SecurityAttributes attributes);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr pointer);

    public static bool IsLow(string path)
    {
        int error = GetNamedSecurityInfo(path, 1, Label, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var descriptor);
        if (error != 0) throw new Win32Exception(error);
        try
        {
            if (!ConvertSecurityDescriptorToStringSecurityDescriptor(descriptor, 1, Label, out var text, IntPtr.Zero))
                throw new Win32Exception();
            try
            {
                string label = Marshal.PtrToStringUni(text);
                return label.Contains(";;;LW)") || label.Contains(";;;S-1-16-4096)");
            }
            finally { LocalFree(text); }
        }
        finally { LocalFree(descriptor); }
    }

    public static void CreateNormal(string path)
    {
        var attributes = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>() };
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor("S:(ML;OICI;NW;;;ME)", 1,
            out attributes.Descriptor, IntPtr.Zero)) throw new Win32Exception();
        try
        {
            if (!CreateDirectory(path, ref attributes)) throw new Win32Exception();
        }
        finally { LocalFree(attributes.Descriptor); }
    }
}
'@
}

function New-StudioPublishDirectory([string]$Path) {
    $parent = [IO.Directory]::CreateDirectory((Split-Path -Parent $Path))
    if ([StudioPublishDirectory]::IsLow($parent.FullName)) {
        Write-Host '父目录为低完整性，新发布目录使用普通桌面完整性，以便注册系统托盘。'
        [StudioPublishDirectory]::CreateNormal($Path)
    } else {
        New-Item -ItemType Directory -Path $Path -ErrorAction Stop | Out-Null
    }
}

function Assert-StudioNativeBackend([string]$Path) {
    # ABI v2 沿用旧文件名，单凭文件存在无法区分错版或旧版。
    $built = Join-Path $PSScriptRoot '../rust/lut-backend/target/x86_64-pc-windows-msvc/release/rust_lut_backend.dll'
    $published = Join-Path $Path 'rust_lut_backend.dll'
    $copies = @(Get-ChildItem -LiteralPath $Path -Recurse -File -Filter 'rust_lut_backend.dll')
    if ($copies.Count -ne 1 -or !(Test-Path -LiteralPath $published -PathType Leaf)) {
        throw '载荷根目录应包含唯一一份 rust_lut_backend.dll。'
    }
    if ((Get-FileHash -LiteralPath $built -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $published -Algorithm SHA256).Hash) {
        throw '载荷中的原生后端与本次 Release x64 编译产物不一致。'
    }
}

function Assert-StudioPublishIntegrity([string]$Path) {
    foreach ($file in Get-ChildItem -LiteralPath $Path -Recurse -File -Filter '*.exe') {
        if ([StudioPublishDirectory]::IsLow($file.FullName)) {
            throw "程序继承了低完整性，无法正常使用系统托盘，停止出包。$($file.FullName)"
        }
    }
}
