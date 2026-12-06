"""段 4 的精确链接增补与改件集合；不得整文件放行已验项目。"""

SERVICES_PATH = "src/MediaTools.Services/MediaTools.Services.csproj"
TIMELINE_PAGES = {"src/MediaTools.WinUI/Pages/TimelinePage.xaml", "src/MediaTools.WinUI/Pages/TimelinePage.xaml.cs"}
S4_CHANGED = TIMELINE_PAGES | {
    SERVICES_PATH, "tools/verify_skeleton.py", "tools/test_verify_skeleton.py",
    "tools/verify_settings.py", "tools/verify_sorter.py", "tools/verify_ingest.py",
}
SERVICES_ADDITION = '''  <!-- 段 4：转换与发现沿用原服务；纯模型只编译一处，不引入 UI 依赖。 -->
  <ItemGroup>
    <Compile Include="..\\..\\..\\src\\MediaTools.Modules\\Resolve\\DraftDiscoveryService.cs" Link="Resolve\\DraftDiscoveryService.cs" />
    <Compile Include="..\\..\\..\\src\\MediaTools.Modules\\Resolve\\ResolveConversionService.cs" Link="Resolve\\ResolveConversionService.cs" />
    <Compile Include="..\\..\\..\\src\\MediaTools.Modules\\Resolve\\ResolveModels.cs" Link="Resolve\\ResolveModels.cs" />
    <Content
      Include="..\\..\\..\\src\\MediaTools.Modules\\Scripts\\jianying_resolve_pipeline.py"
      Link="scripts\\jianying_resolve_pipeline.py"
      CopyToOutputDirectory="PreserveNewest"
      CopyToPublishDirectory="PreserveNewest"
    />
    <Content
      Include="..\\..\\..\\src\\MediaTools.Modules\\Scripts\\jianying_to_resolve.py"
      Link="scripts\\jianying_to_resolve.py"
      CopyToOutputDirectory="PreserveNewest"
      CopyToPublishDirectory="PreserveNewest"
    />
  </ItemGroup>
'''


def restore_services(data: bytes) -> bytes:
    """只扣除这一个确定的增补块，剩余字节仍必须匹配原基线。"""
    newline = "\r\n" if b"\r\n" in data else "\n"
    block = SERVICES_ADDITION.replace("\n", newline).encode("utf-8")
    if data.count(block) != 1:
        raise AssertionError("段零保护文件被改动：转换服务精确增补不匹配")
    return data.replace(block, b"", 1)
