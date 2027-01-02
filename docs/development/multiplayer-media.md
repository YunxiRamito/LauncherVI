# 联机首页的服务器展示

普通玩家可以从顶部导航、命令面板或 `Ctrl+5` 打开线上模式。未登录也可以查看公开目录、公告和服务器状态。旧 `public` 服按在线模式要求登录，白名单另查资格。第三方登录未接入前只允许浏览。游戏服安全递票未就绪时禁止绕过验票直连。

联机首页读取现有 `schemaVersion: 1` 目录。下面是单个条目的可选展示字段。缺失或无法读取媒体时，选服、准入和启动检查仍可使用。

```json
{
  "cover": "https://picui.ogmua.cn/s1/2027/01/02/6b37efde1dd5d.webp",
  "coverSha256": "a6feca1c11b25597e0bf7c615b57575192b15cb1a9991e2bc32d1b20b6951f08",
  "video": "",
  "videoSha256": "",
  "icon": "/media/team.png",
  "presentation": {
    "mode": "text",
    "title": "URSA",
    "font": "russo",
    "scale": 100,
    "focusX": 50,
    "focusY": 50
  }
}
```

| 字段 | 启动器行为 |
| --- | --- |
| `cover` | 铺满背景。裁切时按 `focusX` 和 `focusY` 定位，取 0 到 100 的整数，默认居中。 |
| `mode` 与 `icon` | 服名前始终优先显示本服图标，缺图、加载失败或高对比度时显示系统服务器图标。大标题默认使用 `text` 艺术字，只有 `icon` 模式且图标可用时才换成大图标。列表、服名前缀和大标题共用同一份解码结果。 |
| `title` | 最多 80 个字符。留空时 Ursa 使用 URSA，其余采用服务器名称。菜单和公告使用现有本地化字段。 |
| `font` 与 `scale` | 使用内置的 `russo`、`racing`、`wide`、`condensed` 或 `serif`，默认 `russo`。大小为 60 到 140 的整数百分比，默认 100，按窗口可用空间缩小。 |
| `announcement` | 右上显示当前语言的首行，点击查看全文。无内容时显示空状态。 |

## 媒体读取与回退

- 媒体可用字符串或带 `url` 的对象。单斜线开头的站内路径相对 VI 主站解析。完整地址可用 `vi.ramirinko.top`、`vix.ramirinko.top`、`dl.ramirinko.top` 和 `api.ramirinko.top` 的默认 HTTPS 端口。图片另支持 `picui.ogmua.cn` 和旧站 `vi.ramirinko.cc`。不能含账号、查询串或片段。请求匿名发送，不允许重定向。
- 仅加载 PNG、JPEG、WebP 和 AVIF 静态图片。最大 6 MiB，单边最多 8192 像素，总像素最多 16,777,216。系统解码器不支持时回退。离开页面或切换服务器会取消旧请求，迟到的响应不会覆盖新选择。
- `video` 是可选的 MP4 直链，最大 48 MiB、4096 × 2304。静音循环，首帧就绪前保留封面。加载失败、减少动态或节能时回退到静态展示。高对比度使用主题底色。窗口失焦或隐藏时暂停，切服或离页时释放。
- `coverSha256` 和 `videoSha256` 是对应文件的 64 位十六进制 SHA-256。未提供时只按次加载。格式错误或下载摘要不符则跳过该资源。每次从 `cache/multiplayer-media` 读文件时复核大小、签名和 SHA-256。一致时跳过媒体下载，损坏时重新获取并原子替换。写入时按更新时间保留最多 192 MiB，缓存不可写时仍可使用已校验的下载结果。
- 隔离测试不请求远程媒体。[Unsplash 车库照片](https://images.unsplash.com/photo-1492144534655-ae79c964c9d7)仅供 Debug 合成服务器图标使用，遵循 [Unsplash License](https://unsplash.com/license)。
