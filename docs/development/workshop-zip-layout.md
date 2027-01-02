# 普通 Mod 的 ZIP 目录约定

发布普通原生 Mod 时，推荐一个 ZIP 只放一套入口。加载器文件夹只写一次，配置和资源留在入口旁边的子目录。例如：

```text
Foo.zip
├── README.md
└── mods/
    ├── Foo.dll
    └── Foo/
        ├── settings.ini
        └── assets/icon.png
```

工坊文件预览、工坊安装和手动导入 ZIP 使用同一映射。安装位置由目标和包的 `installLayout` 决定，不由 ZIP 名字决定。`mods-dir` 写入 `mods/`；`auto-larp` 仍按端口规则选择加载目录。兼容层只整理文件，不安装加载器、不转换二进制，也不证明游戏版本适配。

| 旧包中的入口示例 | 兼容处理 |
| --- | --- |
| `Foo-v1/mods/Foo.dll` | 去掉一层包装目录 |
| `DLL_Loader/dlls/Foo.asi`、`Foo-v1/DLL_Loader/dlls/Foo.asi` | 识别已有的加载目录，避免重复嵌套 |
| `Foo/Foo.dll`、`Foo/mods/lib/dependency.dll` | 没有明确入口，保留原有路径映射，不把依赖提到顶层 |

仅当候选目录**直接**包含 `.dll` 或 `.asi`，并且只有一套明确的文件树时才采用新映射。资源子目录的相对路径保持不变。外层可带 `README`、`LICENSE`、`NOTICE`、`CHANGELOG`（无扩展名或 `.txt`、`.md`、`.rst`），这些说明文件不作为 Mod 安装。已有平铺包和标准 `mods/` 包沿用原规则。

若预览提示混合布局，请把不同发行版本拆成不同 ZIP，移除多余入口、链接、大小写重复路径和已停用的插件副本，再重新预览。已有文件或 `.disabled` 副本先在 Mod 页核对归属。不要手动覆盖玩家的配置。VISE、根代理、AppData、专用发行包与 AI 迁移不使用这套目录推断。

回归：`dotnet run --project tests/workshop-store -- --zip-layout`。检查预览无落盘、实际路径与账本一致、启停和卸载使用同一相对路径，失败时保留目标原文件。
