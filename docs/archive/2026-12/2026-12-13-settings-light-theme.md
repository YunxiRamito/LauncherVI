# 浅色主题下设置页文字不可读 · 根因与修复

修复页面：**设置 → Mod**、**设置 → 创意工坊**。同时做了一次全仓扫描，确认其他页面不受同一问题影响。

---

## 1. 现象

浅色主题下：

| 页面 | 看得到的症状 |
| --- | --- |
| 设置 → Mod | 标题、说明文字、下拉框、路径、"尚未安装任何…"提示都接近白色，几乎看不见；「前往创意工坊」按钮是深色 |
| 设置 → 创意工坊 | 同样：标题、说明、搜索框占位符、"仅看已安装"、列表项的作者/描述偏白 |

深色主题下一切正常——所以不是"主题没生效"，而是**浅色主题下有一批元素没有被重新着色**。

---

## 2. 根因：`StaticResource` 只解析一次

两个页面的 XAML 里，颜色是**写死的暗色**：

```xml
<!-- ModsPane.xaml / WorkshopPane.xaml，各 6 个 -->
<SolidColorBrush x:Key="ModsTextBrush"  Color="#F3F5FB" />   <!-- 近白 -->
<SolidColorBrush x:Key="ModsMutedBrush" Color="#96A1BE" />   <!-- 浅灰 -->
<SolidColorBrush x:Key="ModsAccentSoftBrush" Color="#2F1D2C" />
```

元素用**静态绑定**引用它们：

```xml
<TextBlock Foreground="{StaticResource ModsTextBrush}" />
```

而 `ApplyPalette(...)` 以前是这样更新颜色的：

```csharp
Resources["ModsTextBrush"] = text;   // 换掉字典里的实例
```

`StaticResource` 在加载时解析出**画刷对象的引用**并保存下来；之后把字典里的键指向新对象，
**已经绑定过的属性不会重新解析**。于是：

- C# 动态创建的元素（用 `_textBrush` 字段）在 `Refresh()` 后颜色正确；
- XAML 里的静态元素（标题、说明、搜索框、筛选标签、路径、空状态文案）**永远停在 XAML 写死的暗色**。

「前往创意工坊」按钮深色同理——它用的是 `ModsAccentSoftBrush #2F1D2C`。

---

## 3. 修法：改颜色、复用同一实例

让资源画刷**保持同一个对象**，只改它的 `Color`：

```csharp
private SolidColorBrush Recolor(string key, Brush source)
{
    if (Resources[key] is SolidColorBrush target && source is SolidColorBrush solid)
    {
        if (target.Color != solid.Color)
            target.Color = solid.Color;   // 引用该实例的元素（含 XAML 静态绑定）就地更新
        return target;
    }
    return source as SolidColorBrush ?? new SolidColorBrush(Microsoft.UI.Colors.White);
}
```

`ApplyPalette` 里六个字段改成 `Recolor(...)` 的返回值，于是：

- XAML 静态元素：跟着同一实例的颜色变化 → 浅色主题下变成深色文字 ✅
- C# 动态元素：`_textBrush` 等指向同一批实例 ✅
- 深浅主题 / 高对比度：同一条路径
- 非纯色画刷（理论上不会出现）：回退旧行为，不会崩

两个页面各加一个 `Recolor` 私有方法，`ApplyPalette` 的 6 行替换实例改为 6 行 `Recolor`。

---

## 4. 全仓扫描：哪些页面有同样的问题

扫描两个维度：**XAML 里写死的颜色** × **代码里"替换资源实例"**。

| 文件 | 硬编码色 | `StaticResource` | 代码做法 | 结论 |
| --- | --- | --- | --- | --- |
| `Settings/ModsPane.xaml` | 6 | 19 | 替换实例（无兜底） | **坏，已修** |
| `Settings/WorkshopPane.xaml` | 6 | 11 | 替换实例（无兜底） | **坏，已修** |
| `Settings/SettingsPane.xaml`（壳） | 20 | 242 | `SetBrush` 改 Color | 正确 |
| `Settings/ThemePackStorePane.xaml` | 5 | 8 | `SetBrush` 改 Color | 正确 |
| `Settings/GameDirectoryPane.xaml` | 0 | — | 改 Color（6 处） | 正确 |
| `Settings/PluginsPane.xaml` | 0 | — | 改 Color | 正确 |
| `Settings/PrecompilePane.xaml` | 0 | — | 改 Color（6 处） | 正确 |
| `Settings/RepositoryManagePane.xaml` | 0 | — | 改 Color | 正确 |
| `Settings/LaunchParamsFlyoutPane.xaml` | 2 | 42 | 画刷**直接写到元素上**（注释明确"StaticResource 只解析一次"） | 正确 |
| `Repository/LauncherRepositoryPicker.xaml` | 1 | 16 | 替换实例 **+ 把画刷直接写到元素上兜底** | 正确 |
| `MainWindow/LauncherCrashCard.cs` | — | — | 替换 `button.Resources["Button*"]`（控件模板内部查找） | 正确（不同机制） |
| `Shell/LauncherDialog.cs` | — | — | 替换 `dialog.Resources["ContentDialog*"]`（模板内部查找） | 正确（不同机制） |
| `Settings/PortProfileFirstLaunchDialog.cs` | — | — | 同上，控件本地资源 | 正确 |

结论：**只有 `ModsPane` 和 `WorkshopPane` 两个页面**同时满足「XAML 写死暗色 + StaticResource 绑定 + 只替换实例、无元素级兜底」。

其他页面要么已经改 Color，要么把画刷直接写到元素上（`PickerButton.Background = surface`），
要么替换的是控件模板自身会动态查找的本地资源——都不是同一个 bug。

---

## 5. 规则（以后加页面照着做）

如果新页面需要在运行时换主题色，**三选一**，不要用"替换资源实例"：

1. **改 Color**（推荐）：资源画刷保持同一实例，`((SolidColorBrush)Resources[key]).Color = ...`；
2. **直接写元素**：`element.Background = brush` / `element.Foreground = brush`（XAML 里对应的
   `StaticResource` 只当初始值）；
3. **用 `{ThemeResource}`**：只在"跟随系统主题切换"的场合有效，且要求资源同时存在于两套主题字典里。

反例（本次修掉的）：`Resources[key] = newBrush` + XAML `{StaticResource key}`。

---

## 6. 验证

| 项目 | 结果 |
| --- | --- |
| `LauncherVI.csproj` Debug | 构建通过 |
| `PluginManifestChecks` | 103/103 |
| `AdapterContractChecks` | 55/55 |
| `RepositoryBuildChecks` | 513/513 |
| `EngineOperationsChecks` | 84/84 |

**视觉确认需要人工做**（我这边无法自动切主题并点进页面截图）：

1. 切浅色主题 → 设置 → Mod：标题 / 说明 / 下拉框 / 路径 / 空状态文案应为深色可读，按钮与主题协调；
2. 设置 → 创意工坊：标题 / 说明 / 搜索框 / "仅看已安装" / 卡片作者与描述应为深色；
3. 切回深色主题：两页应恢复原来的暗色观感（不能变白）；
4. 高对比度模式下：两页文字仍然可读。

---

## 7. 改动清单

| 文件 | 改动 |
| --- | --- |
| `src/Settings/ModsPane.xaml.cs` | `ApplyPalette` 改 `Recolor` + 新增 `Recolor` 方法 |
| `src/Settings/WorkshopPane.xaml.cs` | 同上 |

共 2 个文件、约 +60/−30 行（两个 `Recolor` 方法 + 注释）。
