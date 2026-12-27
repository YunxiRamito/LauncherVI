# Launcher VI 2.0 主题约定

一个 `.vitheme` 就是一个 ZIP。上传和安装时，压缩包最多 128 MiB（134217728 字节，含边界），解压总量最多 256 MiB，单项最多 64 MiB，根清单最多 1 MiB，最多 2048 个文件和 4096 个 ZIP 条目。截图另传。主题详情只载入静态封面和缩略图，不会执行主题。只安装信任的作品。

## 根清单

```json
{
  "schemaVersion": 2,
  "id": "studio-coast",
  "displayName": "海岸",
  "minLauncherVersion": "2.0.1",
  "skin": {
    "layoutVersion": 1,
    "layouts": { "home": "layouts/home.xml", "settings": "layouts/settings.xml" },
    "styles": ["styles/components.xml"],
    "backgrounds": { "default": "images/sea.jpg", "home": "web/index.html" },
    "assets": ["web/effect.js", "web/effect.css"],
    "appearance": {
      "windowStyle": "custom",
      "cornerRadius": 12,
      "mode": "user",
      "light": { "accent": "#A42260", "background": "#F8F8FC", "text": "#171624" },
      "dark": { "accent": "#FF99BF", "background": "#191728", "text": "#F8F8FC" }
    },
    "animations": { "page": "coast", "dialog": "fade", "control": "slide" },
    "sounds": { "click": "sounds/click.wav", "back": "sounds/back.wav" }
  }
}
```

每个主题至少包含一种有效内容。布局、样式、背景、外观、动画、音效均可独立省略。所有路径使用包内相对路径和正斜杠，HTML 引用的样式、脚本、图片、字体等依赖需列入 `assets`。1.x 的媒体清单继续支持，2.0 也可携带原有启动与载入媒体。

- 顶层 `minLauncherVersion` 可省略。使用 2 到 4 段十进制数字，每段在 0 至 2147483647 之间，版本串最长 32 个字符。也接受前缀 v 或 V。缺失的分段按零比较，`2.0.1` 和 `2.0.1.0` 等价。工坊可以提高要求，不能低于包内声明。降级时保留不兼容的主题文件，升级到满足要求的版本后可以恢复使用。
- `layouts` 支持 `home`、`database`、`workshop`、`settings` 等主页面及 `settings.personalization` 等子页。导航使用 `navigation` 布局。背景使用内容页面键或 `default`。
- `windowStyle` 为 `user`、`windows10`、`windows11` 或 `custom`。默认允许用户选择。自定义圆角 `cornerRadius` 范围为 0 到 48。系统窗口外框仍遵从 Windows 能力。 细选中条的圆角最多为短边的一半，避免两端把直边挤成椭圆。
- `mode` 为 `user`、`light` 或 `dark`。默认采用用户偏好。主题可同时提供亮暗两套色板，或固定一种。颜色为 `#RRGGBB`。切回原生界面时恢复用户偏好。
- `animations` 支持 `intro`、`loading`、`page`、`dialog`、`control`。预设名为 `native`、`none`、`fade`、`slide`、`classic`、`layers`、`coast`、`blocks`。遵循系统减少动画选项。
- `sounds` 的事件包括 `click`、`back`、`select`、`toggleOn`、`toggleOff`、`sliderDrag`、`sliderRelease`、`expand`、`collapse`、`success` 和 `error`。允许 WAV、MP3 和 M4A。
- 主题布局只开放声明式 XML。作者可以排列、装饰和替换受支持的组件，系统操作、紧急更新和权限确认始终由启动器保留。禁止提交原始 XAML、事件处理器、外部资源或可执行文件。

## 制作与导入

从下面的示例复制一个目录，修改 `id`、`displayName` 和对应文件。在启动器源码根目录使用 PowerShell 7.2 或更新版本和 .NET 8 SDK 运行打包命令，输出文件必须位于源码目录外，且不能已经存在。

```powershell
./tools/Build-LauncherSkin.ps1 -Source ./docs/theme-examples/studio-coast -Output ./dist/coast.vitheme
```

打包工具使用启动器导入器验证包的结构，允许为后续版本制作主题。最终兼容性以安装时的启动器版本为准。文件名区分大小写，清单必须位于归档根部，每个资源都要被引用。只把作品需要的文件放在主题目录内。

| 示例 | 适合参考的部分 |
| --- | --- |
| [Tidal Hour](theme-examples/studio-coast/) | 网页背景随页面移动光源、两套色板、定制圆角、调整导航顺序 |
| [Night Signal](theme-examples/studio-mono/) | 固定深色和直角、独立动效预设 |
| [Glass Orchard](theme-examples/studio-layers/) | 重排设置首页与个性化子页、用户可选窗口样式 |
| [Tin Keys](theme-examples/studio-blocks/) | 固定浅色、小圆角和界面音效 |

在「创意工坊 → 主题管理」导入或移除本地作品，在「设置 → 个性化 → 主题 → 启动器主题」选择已安装主题。此处的缩略图用原生控件概括导航和启动按钮，动态背景取自当前运行画面。它不包含桌面、账号或个人目录，也不读取其他窗口。壁纸引擎与自定义背景会暂时恢复原生布局，切回后可重新使用之前的主题。用户手动指定的动画和声音优先。

## 组件和位置

`skin.layouts` 的每个值指向一个 UTF-8 XML 文件。布局根节点的 `page` 与清单键一致。匹配到子页时优先使用该子页，其次使用父页。可用槽位名称见 [SkinLayoutXml.KnownSlots](../src/Theme/SkinLayoutXml.cs)。下例把创意工坊移到首页之后。

```xml
<Layout page="navigation">
  <Slot id="navigation.home" order="0" />
  <Slot id="navigation.workshop" order="1" />
  <Slot id="navigation.database" order="2" />
  <Slot id="navigation.settings" order="3" />
</Layout>
```

- 使用 `order` 调整顺序，`minWidth`、`maxWidth` 选择适用宽度。可定位的组件用 `anchor`、`x`、`y`、`width` 和 `height` 定位，也可用 `Grid` 和 `Stack` 分组。保留原生按钮的绑定、键盘操作和系统确认。
- 样式文件使用 `Styles` 根节点。用 `target` 指定组件，`mode` 可选 `any`、`light`、`dark`，`state` 可选 `normal`、`hover`、`pressed`、`disabled`。支持的按钮模板有 `native`、`solid`、`outline` 和 `quiet`。参考 [启动按钮的亮暗样式](theme-examples/studio-coast/styles/components.xml)。
- 单个 XML 不超过 256 KiB，布局和样式合计不超过 48 个文件、4 MiB。系统标题栏按钮、权限确认、公告与紧急更新不开放替换。
- 按 Ctrl+Shift+E 编辑当前页面，按方向键移动，按住 Shift 微调。修改按主题、布局版本、页面和窗口宽度单独保存。布局结构不再兼容时提升 `layoutVersion`。按 Ctrl+Shift+F12 返回原生界面，启动时也可传入 `--safe-appearance` 临时跳过皮肤。

## 网页背景与跨页动画

图片可用 PNG、JPEG、GIF 和 WebP，视频可用 MP4 或 WebM。视频静音循环。HTML 入口上限为 4 MiB，引用的 CSS、脚本和其他资源都从包内相对路径加载。可以使用 DOM、Canvas 和动画帧。页面在独立的离线环境运行，没有本机文件、联网、外部窗口或原生对象访问权。减少动画、浏览器不可用或隔离条件不满足时，优先显示父级或默认静态图。建议给网页或视频页面配置 `default` 图片作为后备。

同一主题共用一个 HTML 入口时，切页保留原文档和 Canvas。初始化时读取 `window.launcherSkin.page` 和 `window.launcherSkin.dark`，之后监听变化即可。请让渲染循环只启动一次。

```js
const skin = window.launcherSkin;
function syncAppearance() {
  document.documentElement.dataset.page = skin.page;
  document.documentElement.classList.toggle("dark", skin.dark);
}
syncAppearance();
window.addEventListener("launchercontextchange", syncAppearance);
```

事件的 `detail` 只有 `page` 和 `dark` 两个字段。背景不接收键盘和鼠标输入。唯一的原生请求为 `window.launcherSkin.navigate("settings")`，目标限 `home`、`database`、`workshop`、`settings`，每三秒最多一次，启动器在弹窗、游戏或保护状态下可忽略请求。导航按钮优先用原生布局组件。

## 工坊投稿

投稿类别选「主题」。动画、音效、深浅色三个标签可以全不选。标注动画或音效时需包含对应的有效资源或动效预设。深浅色要求允许用户切换模式且同时提供有效的两套色板。固定单一模式的作品也能提交。工坊详情页只显示作者另外上传的静态图片，最多 6 张，首张作为封面，单张 PNG 或 JPEG 上限为 4 MiB。浏览工坊时不会运行主题。
