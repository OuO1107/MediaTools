# HarmonyOS Sans SC 内置字体资产

本目录收录官方原版 HarmonyOS Sans SC 全套 6 个静态字重及原始许可协议，随 MediaTools 完整包与轻量包一起分发，用于保证未安装鸿蒙字体的 Windows 电脑也能使用统一字体，不依赖系统安装，也不对字体文件做任何修改或子集化。

## 来源与完整性

- 官方下载地址：`https://developer.huawei.com/images/download/general/HarmonyOS-Sans.zip`
- 官方压缩包：`52,165,952` 字节，SHA-256：`fb02c86e358cd9aad8d4dfa957ee502381e7ee2e94499a9133add4324b6ce69a`
- 下载与校验时间：2026-12-20（UTC+8）
- 逐文件散列：见同目录 [SHA256SUMS.txt](SHA256SUMS.txt)
- 许可协议：见同目录原件 [LICENSE.txt](LICENSE.txt)（`HarmonyOS Sans Fonts License Agreement`，`32,768` 字节，尾部保留官方原文件 NUL 填充）

## 文件与元数据清单

| 文件 | 字节数 | usWeightClass | name ID 1 | name ID 16 | 资源键 |
| --- | ---: | ---: | --- | --- | --- |
| `HarmonyOS_Sans_SC_Thin.ttf` | 8,408,996 | 250 | `HarmonyOS Sans SC Thin` | `HarmonyOS Sans SC` | `StudioFontThin` |
| `HarmonyOS_Sans_SC_Light.ttf` | 8,336,364 | 300 | `HarmonyOS Sans SC Light` | `HarmonyOS Sans SC` | `StudioFontLight` |
| `HarmonyOS_Sans_SC_Regular.ttf` | 8,261,128 | 400 | `HarmonyOS Sans SC` | （无） | `StudioFontRegular` |
| `HarmonyOS_Sans_SC_Medium.ttf` | 8,227,312 | 500 | `HarmonyOS Sans SC Medium` | `HarmonyOS Sans SC` | `StudioFontMedium` |
| `HarmonyOS_Sans_SC_Bold.ttf` | 8,158,996 | 700 | `HarmonyOS Sans SC` | （无） | `StudioFontBold` |
| `HarmonyOS_Sans_SC_Black.ttf` | 8,125,608 | 900 | `HarmonyOS Sans SC Black` | `HarmonyOS Sans SC` | `StudioFontBlack` |
| `LICENSE.txt` | 32,768 | - | - | - | 随包保留 |

- 6 个字体文件均为静态 TTF（无 `fvar` 可变字体表；官方无 `SemiBold` 600 字重）。
- 6 个字体文件 + `LICENSE.txt` 合计 **`49,551,172` 字节（`47.26 MiB`）**；Deflate-9 压缩约 `33,554,455` 字节（`32.00 MiB`）。
- 均覆盖 29,063 码位（ASCII 95/95、CJK 基本汉字 20,902、CJK 扩展 A 6,582、中文标点 35）。
- 应用内加载 URI 格式：`ms-appx:///Assets/Fonts/<文件名>#HarmonyOS Sans SC`（见 `Themes/StudioTokens.xaml` 与 `StudioFontResources.cs`）。

## 许可摘要（以 `LICENSE.txt` 原文为准）

`Copyright 2021 Huawei Device Co., Ltd.`

`HarmonyOS Sans Fonts Software is licensed under HarmonyOS Sans Fonts License Agreement.`

1. 须在软件内显著声明使用了 HarmonyOS Sans Fonts（已落于设置页“关于与数据”区）。
2. 不得对字体文件或其任何组件做修改（禁止子集化、改表或重新导出）。
3. 不得将字体文件作为独立字体包再分发或出售（仅随本软件分发）。
4. 保留版权声明与完整 `LICENSE.txt`。
