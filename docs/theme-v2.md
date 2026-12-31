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
    "launcherIcon": "images/launcher.png",
    "layouts": { "home": "layouts/home.xml", "settings": "layouts/settings.xml" },
    "styles": ["styles/components.xml"],
    "backgrounds": { "default": "images/sea.jpg", "home": "web/index.html" },
    "assets": ["web/effect.js", "web/effect.css"],
    "appearance": {
      "homeLayout": "centered",
      "settingsLayout": "tiles",
      "widgetStyle": "bevel",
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

每个主题至少包含一种有效内容。图标、布局、样式、背景、外观、动画、音效均可独立省略。所有路径使用包内相对路径和正斜杠，HTML 引用的样式、脚本、图片、字体等依赖需列入 `assets`。1.x 的媒体清单继续支持，2.0 也可携带原有启动与载入媒体。

- 顶层 `minLauncherVersion` 可省略。使用 2 到 4 段十进制数字，每段在 0 至 2147483647 之间，版本串最长 32 个字符。也接受前缀 v 或 V。缺失的分段按零比较，`2.0.1` 和 `2.0.1.0` 等价。工坊可以提高要求，不能低于包内声明。降级时保留不兼容的主题文件，升级到满足要求的版本后可以恢复使用。
- `layouts` 支持 `home`、`database`、`workshop`、`settings` 等主页面及 `settings.personalization` 等子页。导航使用 `navigation` 布局。背景使用内容页面键或 `default`。
- `launcherIcon` 指向 16 到 1024 像素的正方形 PNG，最大 4 MiB。只换图标也能独立成包。该文件无需再列入 `assets`，除非网页背景也要读取它。建议用透明底图，并检查缩至 16 像素时的清晰度。
- `launcherIcon` 用在标题栏品牌旁、窗口大小图标和系统托盘。启动器名称、安装文件和快捷方式保持不变。高对比度、安全启动、壁纸引擎和自定义背景使用默认图标。Windows 可能继续显示已固定的快捷方式图标。
- `appearance.homeLayout` 可取 `native`、`centered` 或 `left`。后两种分别把标题和主操作置于中间或左侧。居中布局在高度不足时将账号移至操作区旁边，给标题和插件留出位置。手动拖过的小组件会保留用户位置。
- `appearance.settingsLayout` 可取 `native`、`tiles`、`list`、`sidebar` 或 `tabs`。总览始终显示可换行的分类说明。`tiles` 是自适应卡片，`list` 是单列清单。后两种扩展卡片布局，进入详情时仍能切换分类。
  - `sidebar` 在设置区可用宽度达到 768 个有效像素时保留左侧分类和说明，空间不足时自动切成顶部标签。
  - `tabs` 将分类横排在详情上方。滚轮可横向浏览，方向键移动焦点，回车进入选项，返回时回到总览。两种布局复用相同的设置项、搜索和返回操作。
  - 这些预设会调整通用、个性化页的设置行和下拉框。插件和其他专用页面继续使用各自的原生控件。
- `appearance.widgetStyle` 可取 `native`、`bevel` 或 `flat`。斜面和平面样式也会调整账号头像、内置弹幕入口、榜单和帧率预览。消息正文优先保留用户选色，身份徽章保持小圆角。以上三项可以自由组合，省略时各自使用 `native`。
- `appearance.material` 默认为 `native`，也可选 `glass`。用 `#AARRGGBB` 设置主操作的半透明填色，完全透明和实色按原值显示。
  - Windows 允许透明效果时，顶栏导航和首页主要按钮可从当前主题的静态 PNG 或 JPEG 壁纸取样，呈现圆角折射和边缘高光。取样只读取主题包内已经校验的文件，不采集窗口、桌面或其他应用画面。
  - 网页背景、动图和不支持取样的设备使用 WinUI 亚克力。设置概览共用一层材质。系统关闭透明、开启节能或使用极速模式时改用实色，高对比度下恢复原生外观。请逐一检查文字对比度。
- 使用启动器通用组件的插件会自动同步卡片、按钮、菜单、徽章和进度条。可通过 `home.widgets` 指定通用文字字体，保留图标、键帽和插件明确选择的字体。插件设置中已编辑的值不随外观切换重置。自行绘制的 `IWidgetView` 可从主题快照的 `WidgetStyle` 和 `CornerRadius` 读取当前生效的样式和圆角。未识别的样式按 `native` 处理。
- `windowStyle` 为 `user`、`windows10`、`windows11` 或 `custom`。默认允许用户选择。自定义圆角 `cornerRadius` 范围为 0 到 48。系统窗口外框仍遵从 Windows 能力。 细选中条的圆角最多为短边的一半，避免两端把直边挤成椭圆。
- `mode` 为 `user`、`light` 或 `dark`。默认采用用户偏好。主题可同时提供亮暗两套色板，或固定一种。颜色为 `#RRGGBB`。切回原生界面时恢复用户偏好。
- `animations` 支持 `intro`、`loading`、`page`、`dialog`、`control`。预设名为 `native`、`none`、`fade`、`slide`、`classic`、`layers`、`coast`、`blocks`。遵循系统减少动画选项。
- `sounds` 的事件包括 `click`、`back`、`select`、`toggleOn`、`toggleOff`、`sliderDrag`、`sliderRelease`、`expand`、`collapse`、`success` 和 `error`。允许 WAV、MP3 和 M4A。
- 主题布局只开放声明式 XML。作者可以排列、装饰和替换受支持的组件，系统操作、紧急更新和权限确认始终由启动器保留。禁止提交原始 XAML、事件处理器、外部资源或可执行文件。

## 分类图标与图册布局

将 `icons/slots.json` 和其中引用的每个 PNG 都列入 `skin.assets`。下例给首页导航和通用设置换图标，并开启图册式设置总览。

```json
{
  "overview": "album",
  "navigation.home": "icons/home.png",
  "settings.general": "icons/gear.png"
}
```

索引为最多 16 KiB 的 JSON 对象，键区分大小写，不可重复。图标尺寸和大小限制与 `launcherIcon` 相同。可共用同一张图片。

- `navigation.` 支持 `home`、`database`、`workshop`、`settings`。宽度不足时保留文字。
- `settings.` 支持 `personalization`、`widgets`、`general`、`account`、`notifications`、`connection`、`gamedirectory`、`repositorysection`、`savessection`、`launchparams`、`precompile`、`updates`、`aiintegration`、`about`。分类栏和对应的首页快捷入口也会使用该图标。
- `overview` 可省略。指定 `album` 时须提供至少一个设置图标。总览按可用宽度自动分为一至五列，末行居中，保留搜索、翻译与键盘操作。搜索栏和选中标记使用主题强调色，并可搭配 `danmakuAccent` 作为第二种印色。分类详情仍遵循 `settingsLayout`。

未提供的图标使用原生字形。旧版 v2 客户端按普通资源处理索引，继续使用原布局和图标。移动账号区后，弹幕插件会在左侧账号旁保留消息列；输入框、回复和历史卡片使用同一边缘，并在榜单滚动时避让。布局首次呈现前会先应用设定中的分类顺序与主题样式。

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

在「创意工坊 → 主题管理」导入或移除本地作品，在「设置 → 个性化 → 主题 → 启动器主题」选择已安装主题。此处的缩略图用原生控件概括图标、导航和首页布局，动态背景可使用当前运行帧。没有画面时尝试读取首页静态图。它不包含桌面、账号或个人目录，也不读取其他窗口。壁纸引擎与自定义背景会暂时恢复原生布局，切回后可重新使用之前的主题。用户手动指定的动画和声音优先。

## 组件和位置

`skin.layouts` 的每个值指向一个 UTF-8 XML 文件。布局根节点的 `page` 与清单键一致。匹配到子页时优先使用该子页，其次使用父页。可用槽位名称见 [SkinLayoutXml.KnownSlots](../src/Theme/SkinLayoutXml.cs)。例如为 `navigation.settings.personalization` 单独指定布局时，其父级依次是 `navigation.settings`、`navigation`。下例将四个链接放在底部，并把创意工坊移到首页之后。

```xml
<Layout page="navigation" dock="bottom" background="#101416">
  <Slot id="navigation.home" order="0" />
  <Slot id="navigation.workshop" order="1" />
  <Slot id="navigation.database" order="2" />
  <Slot id="navigation.settings" order="3" />
</Layout>
```

- 使用 `order` 调整顺序，`minWidth`、`maxWidth` 选择适用宽度。可定位的组件用 `anchor`、`x`、`y`、`width` 和 `height` 定位，也可用 `Grid` 和 `Stack` 分组。保留原生按钮的绑定、键盘操作和系统确认。
- `navigation` 可选 `dock="top"`、`dock="bottom"` 或 `dock="left"`。底栏和左栏可以指定不透明的 `background`。导航只接受四个原生槽的排序和宽度条件。全局使用同一个导航布局可避免切页时链接换位。最小化、最大化和关闭仍在原处。
- 左侧导航占用 152 DIP，使用系统图标和本地化名称。窗口不足 864 × 408 DIP 或放大后无法给正文留出 660 个布局单位时，导航回到顶栏。重新放宽会恢复左侧布局。可用上下方向键切换同栏焦点，用右方向键进入页面。缩略图采用 960 × 540 的示意尺寸。
- `home.widgets` 定位内置榜单。用户在主页手动拖动后以用户位置为准，在小组件设置重置布局可恢复作者位置。`home.menu` 可按宽度显示快捷操作。移动 `home.repository` 和 `home.profile` 时，仓库弹层和弹幕区域会跟随。
- 主体中的 `Slot` 或 `Button` 可指定 `template`，支持 `native`、`solid`、`outline`、`quiet` 和 `bevel`。样式文件使用 `Styles` 根节点。用 `target` 指定组件，`mode` 可选 `any`、`light`、`dark`，`state` 可选 `normal`、`hover`、`pressed`、`focused`、`disabled`。只有四个导航按钮还支持 `selected`。
- `fontFamily` 可配合 `fontAsset` 使用。嵌入字体放在包内 `fonts/` 下，使用 TTF 或 OTF，并登记到 `assets`。请用字体内部的家族名。首页标题的 `fontSize` 作为上限，窗口变窄或仓库名很长时会等比缩小。
- 单个 XML 不超过 256 KiB，布局和样式合计不超过 48 个文件、4 MiB。系统标题栏按钮、权限确认、公告与紧急更新不开放替换。
- 按 Ctrl+Shift+E 编辑当前页面，按方向键移动，按住 Shift 微调。修改按主题、布局版本、页面和窗口宽度单独保存。布局结构不再兼容时提升 `layoutVersion`。按 Ctrl+Shift+F12 返回原生界面，启动时也可传入 `--safe-appearance` 临时跳过皮肤。

## 标题栏和导航样式

```xml
<Styles>
  <Style target="titlebar.surface" background="#101416" borderColor="#FFCB73" borderThickness="1"/>
  <Style target="titlebar.caption" foreground="#F4F4F4" background="#101416"/>
  <Style target="titlebar.assistant" template="quiet" foreground="#FFCB73"/>
  <Style target="titlebar.console" template="outline" borderThickness="1"/>
  <Style target="navigation.home" template="bevel" cornerRadius="0" borderThickness="1"/>
  <Style target="navigation.home" state="selected" background="#335827" foreground="#FFFFFF"/>
  <Style target="navigation.home" state="focused" borderColor="#FFCB73"/>
</Styles>
```

- `titlebar.surface` 允许设置默认底色、底边颜色和 0 到 2 DIP 的底边。原生窗口按钮组 `titlebar.caption` 支持默认、悬停、按下、禁用四态的不透明前景和背景，低对比配色会使用系统兜底。
- `titlebar.assistant` 和 `titlebar.console` 分别对应助手和运行日志。可更换按钮模板、配色、圆角和 0 到 2 DIP 的边框。保留原图标、字号、可见性和点击区域。
- 仅顶栏工具和导航按钮可在 `Style` 的默认状态声明 `template`。导航支持自定义字体，字号与不透明度由外壳负责，边框最多 2 DIP。选中背景为实色或透明度通道达到 192 时，自动省去重复的指示线，保留键盘焦点。透明的选中背景仍用细线标记。
- 原生按钮样式示例见[启动按钮的亮暗样式](theme-examples/studio-coast/styles/components.xml)。

## 网页背景与跨页动画

图片可用 PNG、JPEG、GIF 和 WebP，视频可用 MP4 或 WebM。视频静音循环。HTML 入口上限为 4 MiB，引用的 CSS、脚本和其他资源都从包内相对路径加载。可以使用 DOM、Canvas 和动画帧。页面在独立的离线环境运行，没有本机文件、联网、外部窗口或原生对象访问权。减少动画、浏览器不可用或隔离条件不满足时，优先显示父级或默认静态图。建议给网页或视频页面配置 `default` 图片作为后备。

可以为两种颜色模式分别指定 `backgrounds["default.light"]`、`backgrounds["default.dark"]`，使用 PNG 或 JPEG。对于存储比例与显示比例不同的原始纹理，可加 `skin.imageAspectRatio`，取值 0.25 到 4。例如 16∶9 的场景存成方形纹理时填 `1.77777778`。该值作用于原生图片和对应缩略图，网页背景需在 CSS 内设置比例，抓取的画面不会再次拉伸。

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

事件的 `detail` 包含 `page`、`dark` 和 `fpsHint`。可从 `window.launcherSkin.fpsHint` 读取相同建议值。首页为 30，内页为 12，暂停时为 0。请在暂停时停止绘制，恢复后继续已有动画。背景不接收键盘和鼠标输入。唯一的原生请求为 `window.launcherSkin.navigate("settings")`，目标限 `home`、`database`、`workshop`、`settings`，每三秒最多一次，启动器在弹窗、游戏或保护状态下可忽略请求。导航按钮优先用原生布局组件。

## 工坊投稿

投稿类别选「主题」。动画、音效、深浅色三个标签可以全不选。标注动画或音效时需包含对应的有效资源或动效预设。深浅色要求允许用户切换模式且同时提供有效的两套色板。固定单一模式的作品也能提交。工坊详情页只显示作者另外上传的静态图片，最多 6 张，首张作为封面，单张 PNG 或 JPEG 上限为 4 MiB。浏览工坊时不会运行主题。
