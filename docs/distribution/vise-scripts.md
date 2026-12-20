# 工坊 VISE 脚本包

工坊条目使用 `kind: "mod"`、`packageMode: "mod-package"` 和 `installLayout: "vise-plugins"`。在 `visePackage` 中声明 ZIP 的可信下载地址、准确的字节数和 SHA-256。前置组件为 `community.vise`。只在兼容的构建上发布，并在说明中注明脚本所需的 VISE 版本。

**包含 `scripts/` 的包必须设置 `minLauncherVersion: "1.0.3"` 或更高版本。** 旧版只部署 `plugins/`，会遗漏脚本。不要同时提供普通 `package` 字段。通过文件管理器导入本地 ZIP 的玩家也需要先更新启动器。

## ZIP 布局

ZIP 根目录下至少有一个 `plugins/*.asi` 或 `scripts/*.luau` 入口。不要套一层版本号目录，也不要混入 `mods/` 或 `proxy/`。纯脚本包可以省略整个 `plugins/`。

```text
plugins/
  example.asi
scripts/
  example.luau
  lib/
    example_helpers.luau
  example/
    ui/
      button.png
```

启动器在构建根目录、`bin/`、`bin/vise/` 中查找唯一启用的 `vise_core.dll`，把两个目录按原层级装到它旁边。请为库和资源使用独有的文件名，避免与其他包冲突。路径区分层级，忽略大小写，最多 10 段、384 个 UTF-16 代码单元。禁止 Windows 保留名称、空段、点段、首尾空白、尾点、设备路径、替代数据流、链接和预先添加的 `.disabled` 后缀。

## 安装与维护

- Mod 和插件 ZIP 最大 1 GiB，解压后总大小最多 2 GiB。普通 Mod 和插件超过旧限制（归档 128 MiB 或解压后 256 MiB）时也应将最低版本设为 1.0.3 或更高。
- 停用时，启动器为包内的 DLL、ASI 和 `scripts/` 下的 Luau 文件追加 `.disabled`，配置和资源保留原位。更新和迁移沿用停用状态。
- 安装前会检查目标路径和已登记文件的摘要。遇到已有的同名文件或玩家改动时会停止，不会自动接管。更新会临时备份可替换的文件，失败时回退。卸载只移除该包登记且未被修改的文件。
