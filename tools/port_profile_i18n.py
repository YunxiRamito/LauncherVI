"""4-language (zh-CN / zh-Hant / en / ja) verified option & choice catalog for Launcher VI port profiles."""

from __future__ import annotations

def L(cn: str, tw: str, en: str, ja: str) -> dict[str, str]:
    return {"zh-CN": cn, "zh-Hant": tw, "en": en, "ja": ja}


# Standard value labels (lowercase lookup key -> 4-language label)
CHOICE_LABELS: dict[str, dict[str, str]] = {
    "default": L("默认（跟随游戏）", "預設（跟隨遊戲）", "Default (Game)", "デフォルト（ゲーム既定）"),
    "auto": L("自动", "自動", "Auto", "自動"),
    "off": L("关闭", "關閉", "Off", "オフ"),
    "on": L("开启", "開啟", "On", "オン"),
    "0": L("关闭", "關閉", "Off", "オフ"),
    "1": L("开启", "開啟", "On", "オン"),
    "true": L("开启", "開啟", "On", "オン"),
    "false": L("关闭", "關閉", "Off", "オフ"),
    "none": L("无", "無", "None", "なし"),
    "low": L("低", "低", "Low", "低"),
    "small": L("小", "小", "Small", "小"),
    "large": L("大", "大", "Large", "大"),
    "lite": L("轻量版", "輕量版", "Lite", "軽量版"),
    "int8": L("INT8", "INT8", "INT8", "INT8"),
    "xbox360": L("Xbox 360 图标", "Xbox 360 圖示", "Xbox 360", "Xbox 360"),
    "ps4": L("PS4 图标", "PS4 圖示", "PS4", "PS4"),
    "steamdeck": L("Steam Deck 图标", "Steam Deck 圖示", "Steam Deck", "Steam Deck"),
    "beer": L("Beer 样式", "Beer 樣式", "Beer style", "Beer スタイル"),
    "it": L("意大利语", "義大利文", "Italian", "イタリア語"),
    "ko": L("韩语", "韓文", "Korean", "韓国語"),
    "medium": L("中", "中", "Medium", "中"),
    "high": L("高", "高", "High", "高"),
    "ultra": L("超高", "超高", "Ultra", "ウルトラ"),
    "ultra+": L("极致（Ultra+）", "極致（Ultra+）", "Ultra+", "ウルトラ+"),
    "full": L("完整", "完整", "Full", "フル"),
    "reduced": L("降低", "降低", "Reduced", "低減"),
    "game": L("跟随游戏", "跟隨遊戲", "Game Default", "ゲーム既定"),
    "native": L("原生（DLAA / Native AA）", "原生（DLAA / Native AA）", "Native (AA only)", "ネイティブ（AA のみ）"),
    "ultra_quality": L("超高质量", "超高畫質", "Ultra Quality", "ウルトラ品質"),
    "ultra quality": L("超高质量", "超高畫質", "Ultra Quality", "ウルトラ品質"),
    "quality": L("质量", "畫質", "Quality", "品質"),
    "balanced": L("平衡", "平衡", "Balanced", "バランス"),
    "performance": L("性能", "效能", "Performance", "パフォーマンス"),
    "ultra_performance": L("超高性能", "超高效能", "Ultra Performance", "ウルトラパフォーマンス"),
    "ultra performance": L("超高性能", "超高效能", "Ultra Performance", "ウルトラパフォーマンス"),
    "windowed": L("窗口", "視窗", "Windowed", "ウィンドウ"),
    "borderless": L("无边框全屏", "無邊框全螢幕", "Borderless Fullscreen", "ボーダーレスフルスクリーン"),
    "fullscreen": L("全屏", "全螢幕", "Fullscreen", "フルスクリーン"),
    "unlimited": L("无上限", "無上限", "Unlimited", "無制限"),
    "boost": L("开启 + 加速（Boost）", "開啟 + 加速（Boost）", "On + Boost", "オン + ブースト"),
    "dlss": L("NVIDIA DLSS", "NVIDIA DLSS", "NVIDIA DLSS", "NVIDIA DLSS"),
    "dlss-rr": L("DLSS + 光线重建（RR）", "DLSS + 光線重建（RR）", "DLSS + Ray Reconstruction", "DLSS + レイ再構築（RR）"),
    "fsr": L("AMD FSR", "AMD FSR", "AMD FSR", "AMD FSR"),
    "xess": L("Intel XeSS", "Intel XeSS", "Intel XeSS", "Intel XeSS"),
    "dittosr": L("DittoSR", "DittoSR", "DittoSR", "DittoSR"),
    "ditto": L("DittoSR", "DittoSR", "DittoSR", "DittoSR"),
    "mvfg": L("MVFG（多帧生成）", "MVFG（多幀生成）", "MVFG", "MVFG"),
    "skodar": L("Skodar（需重启游戏）", "Skodar（需重新啟動遊戲）", "Skodar (restart game)", "Skodar（要再起動）"),
    "ngx": L("原生 NGX", "原生 NGX", "Native NGX", "ネイティブ NGX"),
    "streamline": L("NVIDIA Streamline", "NVIDIA Streamline", "NVIDIA Streamline", "NVIDIA Streamline"),
    "mnk": L("仅键鼠", "僅鍵鼠", "Keyboard & Mouse", "キーボード＆マウスのみ"),
    "pad": L("仅手柄", "僅手把", "Gamepad Only", "コントローラーのみ"),
    "xbox": L("Xbox 图标", "Xbox 圖示", "Xbox", "Xbox"),
    "playstation": L("PlayStation 图标", "PlayStation 圖示", "PlayStation", "PlayStation"),
    "nintendo": L("任天堂（Nintendo）图标", "任天堂（Nintendo）圖示", "Nintendo", "Nintendo"),
    "int8-rdna2": L("INT8（RDNA 2 兼容）", "INT8（RDNA 2 相容）", "INT8 (RDNA 2)", "INT8（RDNA 2 互換）"),
    "d": L("预设 D", "預設 D", "Preset D", "プリセット D"),
    "e": L("预设 E", "預設 E", "Preset E", "プリセット E"),
    "f": L("预设 F", "預設 F", "Preset F", "プリセット F"),
    "keyboard": L("键盘按键图标", "鍵盤按鍵圖示", "Keyboard", "キーボード"),
    "series-x": L("Xbox Series X（高画质）", "Xbox Series X（高畫質）", "Xbox Series X", "Xbox Series X"),
    "series-s": L("Xbox Series S（低显存省流）", "Xbox Series S（低顯存省流）", "Xbox Series S", "Xbox Series S"),
    "1 level down": L("降低 1 档", "降低 1 檔", "1 level down", "1 段階ダウン"),
    "2 levels down": L("降低 2 档", "降低 2 檔", "2 levels down", "2 段階ダウン"),
    "strong": L("强", "強", "Strong", "強"),
    "weak": L("弱", "弱", "Weak", "弱"),
    "soft": L("轻柔", "輕柔", "Soft", "ソフト"),
    "light": L("轻微", "輕微", "Light", "弱め"),
    "normal": L("标准", "標準", "Normal", "標準"),
    "quiet": L("安静", "安靜", "Quiet", "静か"),
    "lower": L("较低", "較低", "Lower", "やや低い"),
    "louder": L("较响", "較響", "Louder", "やや大きい"),
    "linear": L("线性", "線性", "Linear", "リニア"),
    "quadratic": L("二次曲线（精细微调）", "二次曲線（精細微調）", "Quadratic", "二次曲線"),
    "dynamic": L("跟随游戏动态", "跟隨遊戲動態", "Dynamic (Game)", "ダイナミック（ゲーム連動）"),
    "black": L("黑色", "黑色", "Black", "ブラック"),
    "dark": L("深色", "深色", "Dark", "ダーク"),
    "plum": L("梅紫色", "梅紫色", "Plum", "プラム"),
    "graphite": L("石墨灰", "石墨灰", "Graphite", "グラファイト"),
    "navy": L("海军蓝", "海軍藍", "Navy", "ネイビー"),
    "petrol": L("石油蓝", "石油藍", "Petrol", "ペトロール"),
    "forest": L("森林绿", "森林綠", "Forest Green", "フォレストグリーン"),
    "wine": L("酒红色", "酒紅色", "Wine", "ワイン"),
    "violet": L("紫罗兰", "紫羅蘭", "Violet", "バイオレット"),
    "brown": L("棕色", "棕色", "Brown", "ブラウン"),
    "midnight": L("午夜蓝", "午夜藍", "Midnight Blue", "ミッドナイトブルー"),
    "magenta": L("品红色", "品紅色", "Magenta", "マゼンタ"),
    "blue": L("蓝色", "藍色", "Blue", "ブルー"),
    "cyan": L("青色", "青色", "Cyan", "シアン"),
    "green": L("绿色", "綠色", "Green", "グリーン"),
    "red": L("红色", "紅色", "Red", "レッド"),
    "orange": L("橙色", "橙色", "Orange", "オレンジ"),
    "purple": L("紫色", "紫色", "Purple", "パープル"),
    "white": L("白色", "白色", "White", "ホワイト"),
    "amber": L("琥珀色", "琥珀色", "Amber", "アンバー"),
    "gray": L("灰色", "灰色", "Gray", "グレー"),
    "picture": L("透明背景", "透明背景", "Transparent", "透過背景"),
    "main": L("主显示器", "主顯示器", "Primary Monitor", "メインモニター"),
    "no cap": L("不限制", "不限制", "No Cap", "無制限"),
    "quick": L("简洁模式", "簡潔模式", "Quick", "クイック"),
    "classic": L("经典模式", "經典模式", "Classic", "クラシック"),
    "fix": L("修复（正常循环）", "修復（正常循環）", "Fix", "修正"),
    "varied": L("多样变化", "多樣變化", "Varied", "変化豊富"),
    "extreme": L("极高变化", "極高變化", "Extreme", "極大"),
    "projection": L("投影补偿", "投影補償", "Projection", "投影補正"),
    "synced": L("同步相机", "同步相機", "Synced", "同期カメラ"),
    "real": L("真实相机", "真實相機", "Real", "リアルカメラ"),
    "notch": L("陷波滤波（Notch）", "陷波濾波（Notch）", "Notch", "ノッチ"),
    "temporal": L("时域稳定", "時域穩定", "Temporal", "テンポラル"),
    "reflections": L("仅关闭反射降噪", "僅關閉反射降噪", "Reflections only", "反射のみ無効"),
    "reflections raw": L("反射原始信号", "反射原始訊號", "Reflections (Raw)", "反射（生データ）"),
    "strip": L("轻量剥离（Strip）", "輕量剝離（Strip）", "Strip", "ストリップ"),
    "raw": L("原始射线（Raw）", "原始射線（Raw）", "Raw", "生データ（Raw）"),
    "sharp": L("锐利", "銳利", "Sharp", "シャープ"),
    "crisp": L("清晰（Crisp）", "清晰（Crisp）", "Crisp", "クリスプ"),
    "max": L("最高（Max）", "最高（Max）", "Max", "最大"),
    "original": L("原始色调", "原始色調", "Original", "オリジナル"),
    "contrast": L("高对比度", "高對比度", "Contrast", "コントラスト"),
    "natural": L("自然", "自然", "Natural", "ナチュラル"),
    "standard": L("标准", "標準", "Standard", "スタンダード"),
    "cinematic": L("电影感", "電影感", "Cinematic", "シネマティック"),
    "tap": L("点按冲刺", "點按衝刺", "Tap", "タップ"),
    "hold_a": L("长按 A/× 冲刺", "長按 A/× 衝刺", "Hold A / Cross", "A / × 長押し"),
    "click": L("按下左摇杆冲刺", "按下左搖桿衝刺", "Click Stick", "スティック押し込み"),
    "hold_stick": L("长按左摇杆冲刺", "長按左搖桿衝刺", "Hold Stick", "スティック長押し"),
    "oklab": L("Oklab", "Oklab", "Oklab", "Oklab"),
    "ictcp": L("ICtCp", "ICtCp", "ICtCp", "ICtCp"),
    "dtucs": L("DTUCS", "DTUCS", "DTUCS", "DTUCS"),
    "trap": L("遇到未实现指令时中止（Trap）", "遇到未實作指令時中止（Trap）", "Trap (halt)", "トラップ（停止）"),
    "zero": L("返回 0 继续执行（推荐）", "傳回 0 繼續執行（推薦）", "Zero (continue)", "ゼロ返し（推奨）"),
    "stub": L("空桩跳过（Stub）", "空樁略過（Stub）", "Stub", "スタブ"),
    "zh-cn": L("简体中文", "簡體中文", "Simplified Chinese", "簡体字中国語"),
    "zh-tw": L("繁體中文", "繁體中文", "Traditional Chinese", "繁体字中国語"),
    "en": L("English", "English", "English", "English"),
    "ja": L("日本語", "日本語", "Japanese", "日本語"),
    "de": L("Deutsch", "Deutsch", "German", "ドイツ語"),
    "fr": L("Français", "Français", "French", "フランス語"),
    "es": L("Español", "Español", "Spanish", "スペイン語"),
    "pl": L("Polski", "Polski", "Polish", "ポーランド語"),
    "pt-br": L("Português (Brasil)", "Português (Brasil)", "Portuguese (Brazil)", "ポルトガル語（ブラジル）"),
    "ru": L("Русский", "Русский", "Russian", "ロシア語"),
    "tr": L("Türkçe", "Türkçe", "Turkish", "トルコ語"),
    "fastest": L("性能核优先（Fastest）", "效能核優先（Fastest）", "Fastest cores", "最速コア優先"),
    "console": L("主机拓扑（Console）", "主機拓撲（Console）", "Console layout", "コンソール配置"),
    "free": L("交给 Windows 调度", "交給 Windows 排程", "Windows default", "Windows 既定"),
    "no-lpe": L("避开低功耗核心（No LP-E）", "避開低功耗核心（No LP-E）", "Avoid LP-E cores", "LP-E コアを除外"),
    "together": L("同 CCD 集中（推荐 X3D）", "同 CCD 集中（推薦 X3D）", "Same CCD (X3D)", "同一 CCD（X3D 推奨）"),
    "split": L("跨 CCD 分离帧线程", "跨 CCD 分離幀執行緒", "Split across CCDs", "CCD 分散"),
    "precision": L("精确模式（Precision）", "精確模式（Precision）", "Precision", "精度優先"),
    "fsr4": L("AMD FSR 4", "AMD FSR 4", "AMD FSR 4", "AMD FSR 4"),
    "fsr4_light": L("AMD FSR 4 Light", "AMD FSR 4 Light", "AMD FSR 4 Light", "AMD FSR 4 Light"),
    "fsr31": L("AMD FSR 3.1", "AMD FSR 3.1", "AMD FSR 3.1", "AMD FSR 3.1"),
    "xbox-keys": L("Xbox 图标", "Xbox 圖示", "Xbox", "Xbox"),
}


# Comprehensive 4-language (label, description) dictionary for all new/missing options across all 19 ports.
# Format: key -> (label_4lang, desc_4lang)
NEW_OPTION_I18N: dict[str, tuple[dict[str, str], dict[str, str]]] = {
    # ---- RenoDX HDR & Tone Mapping ----
    "hdr_tonemap": (
        L("HDR 色调映射", "HDR 色調映射", "HDR Tone Mapping", "HDR トーンマッピング"),
        L("选择 HDR 输出的色调映射方案与 RenoDX 渲染管线。", "選擇 HDR 輸出的色調映射方案與 RenoDX 渲染管線。", "Choose the HDR tone-mapping pipeline and RenoDX grading mode.", "HDR 出力のトーンマッピング方式と RenoDX パイプラインを選択します。"),
    ),
    "hdr_peak_nits": (
        L("HDR 峰值亮度（nits）", "HDR 峰值亮度（nits）", "HDR Peak Brightness (nits)", "HDR ピーク輝度（nits）"),
        L("显示器支持的最大峰值亮度（尼特），留空则自动读取系统设置。", "顯示器支援的最大峰值亮度（尼特），留空則自動讀取系統設定。", "Maximum display peak luminance in nits; leave blank for automatic.", "ディスプレイの最大ピーク輝度（ニト）。空欄で自動取得します。"),
    ),
    "hdr_game_nits": (
        L("HDR 游戏基准亮度（nits）", "HDR 遊戲基準亮度（nits）", "HDR Game Paper White (nits)", "HDR ゲーム基準輝度（nits）"),
        L("HDR 下常规画面与界面纸白亮度参考值（80–500 nits）。", "HDR 下常規畫面與介面紙白亮度參考值（80–500 nits）。", "Reference paper-white luminance for gameplay and HUD in HDR (80–500 nits).", "HDR 時の通常画面および UI の基準白輝度（80〜500 nits）。"),
    ),
    "hdr_paper_white": (
        L("HDR 纸白亮度（nits）", "HDR 紙白亮度（nits）", "HDR Paper White (nits)", "HDR ペーパーホワイト（nits）"),
        L("控制 HDR 模式下漫反射白与 HUD 元素的基准亮度。", "控制 HDR 模式下漫反射白與 HUD 元素的基準亮度。", "Sets the reference white brightness for SDR elements and HUD in HDR.", "HDR モード時の基準白と HUD の明るさを設定します。"),
    ),
    "hdr_peak_brightness": (
        L("HDR 峰值亮度", "HDR 峰值亮度", "HDR Peak Brightness", "HDR ピーク輝度"),
        L("设置向游戏报告的 HDR 显示器峰值亮度上限。", "設定向遊戲報告的 HDR 顯示器峰值亮度上限。", "Configures the peak HDR luminance reported to the game.", "ゲームへ通知する HDR ピーク輝度の上限を設定します。"),
    ),
    "hdr_black_level": (
        L("HDR 黑位基准", "HDR 黑位基準", "HDR Black Level", "HDR 黒レベル"),
        L("微调 HDR 暗部黑位下限，适配 OLED 与分区背光屏幕。", "微調 HDR 暗部黑位下限，適配 OLED 與分區背光螢幕。", "Adjusts the HDR minimum black level for OLED or local-dimming displays.", "OLED やローカルディミング向けに HDR の暗部黒レベルを調整します。"),
    ),
    "hdr_brightness": (
        L("HDR 整体亮度", "HDR 整體亮度", "HDR Brightness", "HDR 全体の明るさ"),
        L("调节 HDR 输出的整体画面明暗偏移。", "調節 HDR 輸出的整體畫面明暗偏移。", "Adjusts overall HDR picture brightness.", "HDR 出力時の全体的な明るさを調整します。"),
    ),
    "hdr_ui_nits": (
        L("HDR 界面亮度（nits）", "HDR 介面亮度（nits）", "HDR UI Brightness (nits)", "HDR UI 輝度（nits）"),
        L("单独控制 HDR 模式下菜单与雷达 HUD 的亮度，避免刺眼。", "單獨控制 HDR 模式下選單與雷達 HUD 的亮度，避免刺眼。", "Controls HUD and menu brightness independently in HDR mode.", "HDR モード時のメニューや HUD の明るさを個別に調整します。"),
    ),
    "hdr_vignette": (
        L("HDR 暗角强度", "HDR 暗角強度", "HDR Vignette Strength", "HDR ビネット強度"),
        L("调整 RenoDX HDR 管线中的屏幕边缘暗角强度（0.00–2.00）。", "調整 RenoDX HDR 管線中的螢幕邊緣暗角強度（0.00–2.00）。", "Controls vignette intensity in the RenoDX HDR pass (0.00–2.00).", "RenoDX HDR 処理における画面端のビネット強度（0.00〜2.00）。"),
    ),
    "hdr_black_floor": (
        L("HDR 黑场底噪（Flare）", "HDR 黑場底噪（Flare）", "HDR Black Floor", "HDR ブラックフロア"),
        L("控制 HDR 最暗部的黑场抬升与泛白抑制（0.00–1.00）。", "控制 HDR 最暗部的黑場抬升與泛白抑制（0.00–1.00）。", "Controls deep shadow black floor compensation in HDR (0.00–1.00).", "HDR 暗部の黒浮き補正を調整します（0.00〜1.00）。"),
    ),
    "hdr_exposure": (
        L("HDR 曝光倍率", "HDR 曝光倍率", "HDR Exposure", "HDR 露出"),
        L("调整 RenoDX HDR 调色阶段的曝光强度（0.05–4.00）。", "調整 RenoDX HDR 調色階段的曝光強度（0.05–4.00）。", "Adjusts exposure multiplier in the RenoDX HDR grading pass (0.05–4.00).", "RenoDX HDR グレーディングの露出倍率（0.05〜4.00）。"),
    ),
    "hdr_highlights": (
        L("HDR 高光强度", "HDR 高光強度", "HDR Highlights", "HDR ハイライト"),
        L("调整 HDR 画面高光区域的亮度压缩与保留（0.00–4.00）。", "調整 HDR 畫面高光區域的亮度壓縮與保留（0.00–4.00）。", "Adjusts HDR highlight roll-off and intensity (0.00–4.00).", "HDR ハイライト領域の強さを調整します（0.00〜4.00）。"),
    ),
    "hdr_shadows": (
        L("HDR 阴影层次", "HDR 陰影層次", "HDR Shadows", "HDR シャドウ"),
        L("调整 HDR 画面暗部阴影的对比与细节可见度（0.00–4.00）。", "調整 HDR 畫面暗部陰影的對比與細節可見度（0.00–4.00）。", "Adjusts HDR shadow depth and dark-area contrast (0.00–4.00).", "HDR 暗部の階調とシャドウ深さを調整します（0.00〜4.00）。"),
    ),
    "hdr_contrast": (
        L("HDR 对比度", "HDR 對比度", "HDR Contrast", "HDR コントラスト"),
        L("调整 RenoDX HDR 调色后的整体明暗对比度（0.00–4.00）。", "調整 RenoDX HDR 調色後的整體明暗對比度（0.00–4.00）。", "Controls overall tonal contrast in RenoDX HDR grading (0.00–4.00).", "RenoDX HDR の全体コントラストを調整します（0.00〜4.00）。"),
    ),
    "hdr_saturation": (
        L("HDR 色彩饱和度", "HDR 色彩飽和度", "HDR Saturation", "HDR 彩度"),
        L("调整 HDR 画面全局色彩饱和度（0.00–4.00）。", "調整 HDR 畫面全域色彩飽和度（0.00–4.00）。", "Controls global color saturation in HDR grading (0.00–4.00).", "HDR 画面全体の彩度を調整します（0.00〜4.00）。"),
    ),
    "hdr_highlight_saturation": (
        L("HDR 高光饱和度", "HDR 高光飽和度", "HDR Highlight Saturation", "HDR ハイライト彩度"),
        L("控制高亮灯光与天空区域在 HDR 下的色彩饱和保持度。", "控制高亮燈光與天空區域在 HDR 下的色彩飽和保持度。", "Controls color saturation retained in bright HDR highlights.", "高輝度領域での彩度維持バランスを調整します。"),
    ),
    "hdr_blowout": (
        L("HDR 高光过曝消色", "HDR 高光過曝消色", "HDR Blowout", "HDR ブローアウト"),
        L("控制极亮高光向白色自然过渡的柔和程度（0.00–1.00）。", "控制極亮高光向白色自然過渡的柔和程度（0.00–1.00）。", "Controls highlight desaturation roll-off toward white (0.00–1.00).", "極高輝度部の白飛びロールオフを調整します（0.00〜1.00）。"),
    ),
    "hdr_blowout_restoration": (
        L("HDR 高光色彩恢复", "HDR 高光色彩恢復", "HDR Blowout Restoration", "HDR ブローアウト復元"),
        L("在原版色调映射丢失饱和的高光处恢复原始色相。", "在原版色調映射遺失飽和的高光處恢復原始色相。", "Restores chromaticity in highlights clipped by the original tonemapper.", "既定トーンマップで失われた高輝度部の色を復元します。"),
    ),
    "hdr_hue_correction": (
        L("HDR 色相校正", "HDR 色相校正", "HDR Hue Correction", "HDR 色相補正"),
        L("修正高亮度下偏黄或偏紫的色相偏移（0.00–1.00）。", "修正高亮度下偏黃或偏紫的色相偏移（0.00–1.00）。", "Corrects hue shifts in bright highlights (0.00–1.00).", "高輝度時の色相ズレを補正します（0.00〜1.00）。"),
    ),
    "hdr_grade_strength": (
        L("HDR 原版调色混合强度", "HDR 原版調色混合強度", "HDR Grade Strength", "HDR カラーグレーディング強度"),
        L("控制游戏原有电影滤镜在 HDR 输出中的混合比例（0.00–2.00）。", "控制遊戲原有電影濾鏡在 HDR 輸出中的混合比例（0.00–2.00）。", "Blends the title's original color grading into HDR output (0.00–2.00).", "ゲーム固有のカラーグレーディングの適用強度（0.00〜2.00）。"),
    ),
    "hdr_grade_hue_correction": (
        L("HDR 调色色相校正", "HDR 調色色相校正", "HDR Grade Hue Correction", "HDR グレーディング色相補正"),
        L("平衡原版调色滤镜引入的色相偏移（0.00–1.00）。", "平衡原版調色濾鏡引入的色相偏移（0.00–1.00）。", "Balances hue shifts introduced by the game's color grading (0.00–1.00).", "ゲーム側グレーディングによる色相ズレを補正します（0.00〜1.00）。"),
    ),
    "hdr_saturation_correction": (
        L("HDR 饱和度校正", "HDR 飽和度校正", "HDR Saturation Correction", "HDR 彩度補正"),
        L("抑制高光段色彩溢出与过饱和（0.00–1.00）。", "抑制高光段色彩溢出與過飽和（0.00–1.00）。", "Tames oversaturated highlights in HDR tone mapping (0.00–1.00).", "HDR トーンマッピング時の過度な彩度を抑えます（0.00〜1.00）。"),
    ),
    "hdr_white_clip": (
        L("HDR 白场裁切点", "HDR 白場裁切點", "HDR White Clip", "HDR ホワイトクリップ"),
        L("设定 HDR 高光裁切阈值，较高数值保留更多极亮细节。", "設定 HDR 高光裁切閾值，較高數值保留更多極亮細節。", "Sets the HDR white clip point; higher values preserve bright detail.", "HDR の白クリップ閾値を設定します。"),
    ),
    "hdr_gamma_correction": (
        L("HDR 伽马校正曲线", "HDR 伽馬校正曲線", "HDR Gamma Correction", "HDR ガンマ補正"),
        L("选择 SDR 转 HDR 时使用的参考伽马曲线（2.2 / 2.4 / 无）。", "選擇 SDR 轉 HDR 時使用的參考伽馬曲線（2.2 / 2.4 / 無）。", "Selects the EOTF gamma correction curve (2.2 / 2.4 / none).", "SDR→HDR 変換時のガンマ補正カーブを選択します。"),
    ),
    "hdr_hue_processor": (
        L("HDR 色相处理空间", "HDR 色相處理空間", "HDR Hue Processor", "HDR 色相処理空間"),
        L("选择 HDR 色调映射所使用的感知色彩空间（Oklab / ICtCp / DTUCS）。", "選擇 HDR 色調映射所使用的感知色彩空間（Oklab / ICtCp / DTUCS）。", "Perceptual color space used for HDR hue preservation.", "HDR の色相処理に使用する知覚色空間を選択します。"),
    ),
    "hdr_per_channel": (
        L("HDR 分通道映射", "HDR 分通道映射", "HDR Per-Channel Tonemap", "HDR チャンネル別トーンマップ"),
        L("对 RGB 通道独立做色调映射，模拟经典主机过曝高光观感。", "對 RGB 通道獨立做色調映射，模擬經典主機過曝高光觀感。", "Applies tonemapping per RGB channel for classic bright-highlight roll-off.", "RGB 各チャンネル個別にトーンマップを適用します。"),
    ),
    "hdr_renodx_upgrade": (
        L("RenoDX 渲染管线升级", "RenoDX 渲染管線升級", "RenoDX Pipeline Upgrade", "RenoDX パイプライン拡張"),
        L("启用 RenoDX 高精度 HDR 渲染缓冲升级以消除色带。", "啟用 RenoDX 高精度 HDR 渲染緩衝升級以消除色帶。", "Enables RenoDX higher-precision HDR render targets to reduce banding.", "RenoDX による高精度 HDR ターゲット拡張を有効にします。"),
    ),
    "hdr_dither": (
        L("HDR 抖动抗色带", "HDR 抖動抗色帶", "HDR Dithering", "HDR ディザリング"),
        L("调节 HDR 输出抖动强度以减少天空与暗部色阶断层（0.00–4.00）。", "調節 HDR 輸出抖動強度以減少天空與暗部色階斷層（0.00–4.00）。", "Controls HDR output dithering strength to suppress color banding.", "空や暗部のバンディングを抑えるディザ強度を調整します。"),
    ),
    "clamp_hdr": (
        L("限制 HDR 异常亮斑", "限制 HDR 異常亮斑", "Clamp HDR Fireflies", "HDR 異常輝点クランプ"),
        L("钳制极端数值像素，防止光追或 HDR 场景出现闪烁亮斑。", "鉗制極端數值像素，防止光追或 HDR 場景出現閃爍亮斑。", "Clamps extreme HDR luminance values to prevent firefly artifacts.", "極端な輝度値をクランプして光追・HDR の輝点ノイズを防ぎます。"),
    ),
    "hdr_look": (
        L("HDR 观感风格", "HDR 觀感風格", "HDR Look", "HDR ルック"),
        L("选择 HDR 整体观感：原始、柔和（高光不刺眼）或高对比度。", "選擇 HDR 整體觀感：原始、柔和（高光不刺眼）或高對比度。", "Choose HDR visual tone: Original, Soft highlights, or deeper Contrast.", "HDR の見え方（オリジナル / ソフト / コントラスト）を選択します。"),
    ),

    # ---- Upscaling / DLSS 5 / Path Tracing / RT / Reflections ----
    "path_tracing": (
        L("路径追踪（实验性）", "路徑追蹤（實驗性）", "Path Tracing (Experimental)", "パストレーシング（実験的）"),
        L("启用全场景路径追踪光照（需 RTX 显卡与 DLSS 光线重建，显存和帧率开销较高）。", "啟用全場景路徑追蹤光照（需 RTX 顯卡與 DLSS 光線重建，顯存和幀率開銷較高）。", "Enables experimental path-traced lighting (requires RTX GPU and DLSS RR).", "実験的なパストレーシング光照を有効にします（RTX + DLSS RR 推奨）。"),
    ),
    "dlss_model": (
        L("DLSS 模型预设", "DLSS 模型預設", "DLSS Model Preset", "DLSS モデルプリセット"),
        L("指定 DLSS 超分辨率使用的神经网络模型版本（J / K / L / M）。", "指定 DLSS 超解析度使用的神經網路模型版本（J / K / L / M）。", "Selects the NVIDIA DLSS super-resolution transformer/CNN preset.", "DLSS 超解像で使用するモデルプリセットを選択します。"),
    ),
    "dlss_stabilise": (
        L("DLSS 稳定器（实验性）", "DLSS 穩定器（實驗性）", "DLSS Stabiliser (Experimental)", "DLSS スタビライザー（実験的）"),
        L("在 DLSS 后增加一道滤波以减轻光追反射和阴影的细碎闪烁噪点。", "在 DLSS 後增加一道濾波以減輕光追反射和陰影的細碎閃爍噪點。", "Post-DLSS pass to stabilise shimmering ray-traced reflection and shadow noise.", "DLSS 後にレイトレース反射や影の細かなちらつきを抑えます。"),
    ),
    "upscaler_stabilise": (
        L("超分画面稳定器", "超分畫面穩定器", "Upscaler Stabiliser", "アップスケーラー安定化"),
        L("平滑超分辨率后的光追微噪点，改善远景与水面闪烁。", "平滑超解析度後的光追微噪點，改善遠景與水面閃爍。", "Stabilises fine ray-traced noise after upscaling.", "アップスケール後の細かなレイトレースノイズを安定化します。"),
    ),
    "fsr_ray_regen": (
        L("AMD FSR 光线再生（实验性）", "AMD FSR 光線再生（實驗性）", "AMD FSR Ray Regeneration", "AMD FSR Ray Regeneration"),
        L("启用 AMD FSR Ray Regeneration 降噪器（适用于 Radeon RX 9000 + FSR）。", "啟用 AMD FSR Ray Regeneration 降噪器（適用於 Radeon RX 9000 + FSR）。", "Enables AMD FSR Ray Regeneration denoiser on supported RDNA 4 GPUs.", "対応 AMD GPU で FSR Ray Regeneration デノイザーを有効にします。"),
    ),
    "title_denoisers": (
        L("游戏内置光追降噪", "遊戲內建光追降噪", "Title RT Denoisers", "ゲーム内蔵 RT デノイザー"),
        L("搭配 DLSS 光线重建时控制是否关闭游戏自带的光追降噪通道。", "搭配 DLSS 光線重建時控制是否關閉遊戲自帶的光追降噪通道。", "Controls whether the game's built-in RT denoisers run alongside DLSS RR.", "DLSS RR 併用時にゲーム側の RT デノイザーを制御します。"),
    ),
    "gi_after_ultra": (
        L("Ultra 后全局光照兼容", "Ultra 後全域光照相容", "GI After Ultra (Experimental)", "Ultra 後の GI 互換（実験的）"),
        L("修复局内把全局光照从 Ultra 调低后反射探针残留导致的异常。", "修復局內把全域光照從 Ultra 調低後反射探針殘留導致的異常。", "Mitigates probe artifacts when lowering Global Illumination from Ultra mid-session.", "セッション中に GI を Ultra から下げた際の反射不具合を抑えます。"),
    ),
    "ray_tracing": (
        L("硬件光线追踪", "硬體光線追蹤", "Hardware Ray Tracing", "ハードウェアレイトレーシング"),
        L("控制光线追踪总开关或降低光追开销（关闭可大幅减负）。", "控制光線追蹤總開關或降低光追開銷（關閉可大幅減負）。", "Master ray-tracing mode; turning off lowers GPU load significantly.", "レイトレーシングの全体設定。オフで GPU 負荷を大きく下げます。"),
    ),
    "reflection_rays": (
        L("反射光线分辨率", "反射光線解析度", "Reflection Ray Resolution", "反射レイ解像度"),
        L("选择反射光线追踪采用游戏原版半分辨率还是全分辨率。", "選擇反射光線追蹤採用遊戲原版半解析度還是全解析度。", "Traces reflection rays at the game's default half resolution or full resolution.", "反射レイトレーシングの解像度（ゲーム既定 / フル）を選択します。"),
    ),
    "reflection_raw": (
        L("原始反射信号", "原始反射訊號", "Raw Reflections", "生反射データ"),
        L("向光线重建直接输送未过滤的反射信号，画面更锐利。", "向光線重建直接輸送未過濾的反射訊號，畫面更銳利。", "Feeds unfiltered raw reflections into Ray Reconstruction for sharper mirrors and water.", "未フィルタの反射をレイ再構築へ渡し、鏡面や水面を鮮明にします。"),
    ),
    "raw_reflections": (
        L("原始反射信号（Raw）", "原始反射訊號（Raw）", "Raw Reflections", "生反射データ"),
        L("跳过游戏自带模糊滤波，输出更清晰锐利的反射画面。", "略過遊戲自帶模糊濾波，輸出更清晰銳利的反射畫面。", "Bypasses the title's reflection blur pass for sharper reflections.", "ゲーム側の反射ぼかしを省き、鮮明な反射を描画します。"),
    ),
    "full_reflections": (
        L("全分辨率反射", "全解析度反射", "Full-Resolution Reflections", "フル解像度反射"),
        L("以全渲染分辨率追踪反射光线，显著提升水体与玻璃清晰度（开销较高）。", "以全渲染解析度追蹤反射光線，顯著提升水體與玻璃清晰度（開銷較高）。", "Traces reflections at full render resolution (sharper, higher GPU cost).", "フル解像度で反射を追跡します（高画質・高負荷）。"),
    ),
    "beer_rr": (
        L("Beer 锐利反射光线重建", "Beer 銳利反射光線重建", "Beer Sharp RR Reflections", "Beer シャープ RR 反射"),
        L("开启社区改进的逐像素光线重建反射方案，显著提升水面与地面倒影清晰度。", "開啟社群改進的逐像素光線重建反射方案，顯著提升水面與地面倒影清晰度。", "Enables sharp per-pixel reflection feeding for DLSS Ray Reconstruction.", "DLSS レイ再構築向けの鮮明な反射パスを有効にします。"),
    ),
    "speckle_filter": (
        L("反射噪点过滤", "反射噪點過濾", "Reflection Speckle Filter", "反射ノイズフィルタ"),
        L("平滑粗糙表面与地面在光追反射中出现的白色噪点颗粒。", "平滑粗糙表面與地面在光追反射中出現的白色噪點顆粒。", "Reduces bright specular speckle noise on rough floors and surfaces.", "粗い床面などのレイトレース反射ノイズを軽減します。"),
    ),
    "sun_shadow_rays": (
        L("太阳光追阴影射线数", "太陽光追陰影射線數", "Sun Shadow Ray Count", "太陽光追シャドウレイ数"),
        L("设置每像素太阳光追阴影追踪的射线采样数量。", "設定每像素太陽光追陰影追蹤的射線取樣數量。", "Number of rays traced per pixel for ray-traced sun shadows.", "太陽光レイトレース影のピクセル当たりレイ数を指定します。"),
    ),
    "shadow_sharpness": (
        L("阴影锐度", "陰影銳度", "Shadow Sharpness", "影のシャープさ"),
        L("调节游戏阴影边缘的柔和或锐利程度。", "調節遊戲陰影邊緣的柔和或銳利程度。", "Adjusts how crisp or soft shadow edges appear.", "影の輪郭の鮮明さを調整します。"),
    ),
    "shadow_smoothing": (
        L("阴影平滑滤波", "陰影平滑濾波", "Shadow Smoothing", "影のスムージング"),
        L("控制光追与贴图阴影边缘的平滑滤波强度。", "控制光追與貼圖陰影邊緣的平滑濾波強度。", "Controls shadow edge smoothing filter strength.", "影のエッジ平滑フィルタの強さを調整します。"),
    ),
    "upscaler_sharpener": (
        L("超分锐化滤镜", "超分銳化濾鏡", "Upscaler Sharpening Filter", "アップスケール鮮明化フィルタ"),
        L("选择超分后采用的锐化算法（NIS / CAS / RCAS）。", "選擇超分後採用的銳化演算法（NIS / CAS / RCAS）。", "Selects the sharpening filter backend (NIS, CAS, or RCAS).", "アップスケール後の鮮明化フィルタ方式を選択します。"),
    ),
    "luma_sharpen": (
        L("亮度锐化（LumaSharpen）", "亮度銳化（LumaSharpen）", "Luma Sharpen", "輝度シャープ（LumaSharpen）"),
        L("基于亮度通道进行轻度画面锐化，提升纹理细节观感。", "基於亮度通道進行輕度畫面銳化，提升紋理細節觀感。", "Applies luminance-based post-process sharpening.", "輝度ベースのポストシャープを適用します。"),
    ),
    "vibrance": (
        L("自然饱和度（Vibrance）", "自然飽和度（Vibrance）", "Color Vibrance", "自然な彩度（Vibrance）"),
        L("智能提升低饱和区域的色彩鲜艳度而不过曝肤色。", "智慧提升低飽和區域的色彩鮮豔度而不過曝膚色。", "Boosts muted colors subtly without oversaturating skin tones.", "肌のトーンを保ちながら控えめな色を鮮やかに補正します。"),
    ),
    "nr_intensity": (
        L("DLSS 5 模型强度", "DLSS 5 模型強度", "DLSS 5 Model Intensity", "DLSS 5 モデル強度"),
        L("控制 DLSS 5 神经渲染对画面重绘的强度比例（0%–100%）。", "控制 DLSS 5 神經渲染對畫面重繪的強度比例（0%–100%）。", "Controls overall neural rendering strength for DLSS 5 (0%–100%).", "DLSS 5 ニューラル描画の適用強度（0%〜100%）。"),
    ),
    "nr_structure": (
        L("DLSS 5 局部细节强度", "DLSS 5 局部細節強度", "DLSS 5 Local Detail", "DLSS 5 局所ディテール"),
        L("控制 DLSS 5 在建筑与物体细微结构上的增强幅度。", "控制 DLSS 5 在建築與物體細微結構上的增強幅度。", "Controls fine-structure detail enhancement in DLSS 5.", "DLSS 5 の微細構造ディテール強度を調整します。"),
    ),
    "nr_tone": (
        L("DLSS 5 局部色调强度", "DLSS 5 局部色調強度", "DLSS 5 Local Tone", "DLSS 5 局所トーン"),
        L("控制 DLSS 5 局部明暗与对比度的改写幅度。", "控制 DLSS 5 局部明暗與對比度的改寫幅度。", "Controls local brightness and tone adjustment in DLSS 5.", "DLSS 5 の局所的な明暗・トーン補正強度を調整します。"),
    ),
    "nr_skin": (
        L("DLSS 5 人物肤质细节", "DLSS 5 人物膚質細節", "DLSS 5 Skin Detail", "DLSS 5 肌ディテール"),
        L("控制 DLSS 5 自动遮罩对角色皮肤与面部细节的处理强度。", "控制 DLSS 5 自動遮罩對角色皮膚與面部細節的處理強度。", "Controls DLSS 5 neural detail intensity on character skin and faces.", "キャラクターの肌や顔に対する DLSS 5 の処理強度を調整します。"),
    ),
    "nr_preset": (
        L("DLSS 5 模型预设", "DLSS 5 模型預設", "DLSS 5 Model Preset", "DLSS 5 モデルプリセット"),
        L("选择 DLSS 5 神经渲染内部模型档位（Auto / A / B）。", "選擇 DLSS 5 神經渲染內部模型檔位（Auto / A / B）。", "Selects the DLSS 5 internal neural model preset.", "DLSS 5 の内部モデルプリセットを選択します。"),
    ),

    # ---- Frame Generation / Latency / Display ----
    "antilag2": (
        L("AMD Anti-Lag 2", "AMD Anti-Lag 2", "AMD Anti-Lag 2", "AMD Anti-Lag 2"),
        L("降低 AMD 显卡端到端输入延迟（帧生成开启时自动协同）。", "降低 AMD 顯卡端到端輸入延遲（幀生成開啟時自動協同）。", "Reduces input latency on AMD Radeon GPUs via Anti-Lag 2.", "AMD Radeon GPU の入力遅延を低減する Anti-Lag 2 を制御します。"),
    ),
    "reflex_warp": (
        L("Reflex 2 Frame Warp（实验性）", "Reflex 2 Frame Warp（實驗性）", "Reflex 2 Frame Warp", "Reflex 2 Frame Warp"),
        L("在输出前按最新视角旋转帧画面以降低第一人称视角延迟（需 nvngx_latewarp.dll）。", "在輸出前按最新視角旋轉幀畫面以降低第一人稱視角延遲（需 nvngx_latewarp.dll）。", "Warps frames to the latest camera look angle before present (requires Late Warp DLL).", "表示直前に最新視点へフレーム補正し遅延を下げます。"),
    ),
    "reflex_2": (
        L("NVIDIA Reflex 2（Frame Warp）", "NVIDIA Reflex 2（Frame Warp）", "NVIDIA Reflex 2", "NVIDIA Reflex 2"),
        L("启用 Reflex 2 低延迟帧扭曲补偿（需 RTX 显卡与 Late Warp 运行库）。", "啟用 Reflex 2 低延遲幀扭曲補償（需 RTX 顯卡與 Late Warp 執行庫）。", "Enables NVIDIA Reflex 2 Frame Warp low-latency mode.", "NVIDIA Reflex 2 低遅延モードを有効にします。"),
    ),
    "reflex_limit": (
        L("Reflex 帧率协同上限", "Reflex 幀率協同上限", "Reflex Frame Limiter", "Reflex フレーム制限"),
        L("交由 Reflex 调度器执行帧时间限帧，减少微卡顿。", "交由 Reflex 排程器執行幀時間限幀，減少微卡頓。", "Uses Reflex pacing to cap frame rate with steadier frame times.", "Reflex スケジューラによるフレーム間隔制御を行います。"),
    ),
    "fg_camera": (
        L("帧生成镜头模式", "幀生成鏡頭模式", "Frame-Gen Camera Mode", "フレーム生成カメラ方式"),
        L("控制帧生成所使用的相机矩阵来源（投影 / 同步 / 真实），改善旋转残影。", "控制幀生成所使用的相機矩陣來源（投影 / 同步 / 真實），改善旋轉殘影。", "Selects camera matrix source for frame generation to reduce turn artifacts.", "フレーム生成のカメラ行列ソースを選択し残像を抑えます。"),
    ),
    "fg_dilated": (
        L("帧生成运动矢量膨胀", "幀生成運動向量膨脹", "FG Dilated Motion Vectors", "FG 膨張モーションベクトル"),
        L("向帧生成器提供膨胀后的运动矢量以改善前景边缘撕裂。", "向幀生成器提供膨脹後的運動向量以改善前景邊緣撕裂。", "Passes dilated motion vectors to frame generation for cleaner silhouettes.", "前景エッジの乱れを抑えるため膨張モーションベクトルを使用します。"),
    ),
    "fg_jittered": (
        L("帧生成抖动运动矢量", "幀生成抖動運動向量", "FG Jittered Motion Vectors", "FG ジッターモーションベクトル"),
        L("控制帧生成输入运动矢量是否保留 TAA 亚像素抖动偏移。", "控制幀生成輸入運動向量是否保留 TAA 亞像素抖動偏移。", "Controls whether jittered motion vectors are supplied to frame generation.", "フレーム生成へジッター付きモーションベクトルを渡すか制御します。"),
    ),
    "even_pacing": (
        L("均匀帧步调", "均勻幀步調", "Even Frame Pacing", "均等フレームペーシング"),
        L("平滑相邻两帧的提交间隔，减轻高帧率下的画面抖动。", "平滑相鄰兩幀的提交間隔，減輕高幀率下的畫面抖動。", "Evens out frame presentation intervals to reduce micro-stutter.", "フレーム間隔を均等化してマイクロスタッターを軽減します。"),
    ),
    "present_queue": (
        L("独立呈现队列", "獨立呈現佇列", "Dedicated Present Queue", "専用プレゼントキュー"),
        L("使用独立提交队列优化交换链呈现时机。", "使用獨立提交佇列最佳化交換鏈呈現時機。", "Uses a dedicated present queue to smooth swapchain presentation.", "専用キューを用いてスワップチェーン提示を安定化します。"),
    ),
    "background_fps": (
        L("后台帧率上限", "背景幀率上限", "Background FPS Limit", "バックグラウンド FPS 上限"),
        L("窗口失去焦点切到后台时的帧率上限，降低风扇噪音与功耗。", "視窗失去焦點切到背景時的幀率上限，降低風扇噪音與功耗。", "Caps FPS while the game window is unfocused to save power.", "ウィンドウ非アクティブ時の FPS 上限を設定して省電力化します。"),
    ),
    "monitor": (
        L("启动显示器", "啟動顯示器", "Target Monitor", "表示モニター"),
        L("多屏环境下指定游戏启动时所在的显示器编号。", "多螢幕環境下指定遊戲啟動時所在的顯示器編號。", "Selects which display monitor the game window opens on.", "マルチモニター環境でゲームを起動するモニターを指定します。"),
    ),
    "stretch": (
        L("拉伸铺满窗口", "拉伸鋪滿視窗", "Stretch to Window", "ウィンドウに合わせて引き伸ばす"),
        L("画面比例与屏幕不一致时拉伸填满整个窗口，而非保留黑边。", "畫面比例與螢幕不一致時拉伸填滿整個視窗，而非保留黑邊。", "Stretches the image to fill the window instead of letterboxing.", "黒帯を付けずウィンドウ全体へ映像を引き伸ばします。"),
    ),
    "ultrawide_menus": (
        L("超宽屏界面铺满", "超寬螢幕介面鋪滿", "Ultrawide Menus", "ウルトラワイドメニュー"),
        L("在 21:9 / 32:9 超宽屏上将菜单、地图与手机界面铺满全宽。", "在 21:9 / 32:9 超寬螢幕上將選單、地圖與手機介面鋪滿全寬。", "Expands menus, map, and phone UI across 21:9 and 32:9 displays.", "21:9 / 32:9 画面でメニューやマップを横幅いっぱいに広げます。"),
    ),
    "skip_game_taa": (
        L("跳过游戏自带 TAA", "略過遊戲自帶 TAA", "Skip Game TAA", "ゲーム内蔵 TAA をスキップ"),
        L("启用外部超分时强制跳过游戏原生时域抗锯齿通道。", "啟用外部超分時強制略過遊戲原生時域抗鋸齒通道。", "Bypasses the title's built-in TAA pass when using an external upscaler.", "外部アップスケーラー使用時にゲーム標準の TAA を無効化します。"),
    ),
    "no_vignette": (
        L("移除屏幕暗角", "移除螢幕暗角", "Remove Vignette", "ビネットを無効化"),
        L("关闭画面四周的暗角压暗效果，让视野边缘更通透。", "關閉畫面四周的暗角壓暗效果，讓視野邊緣更通透。", "Removes darkened corners around the screen edges.", "画面四隅の暗角（ビネット）効果を無効にします。"),
    ),
    "screen_gradient": (
        L("屏幕边缘渐变", "螢幕邊緣漸層", "Screen Edge Gradient", "画面端グラデーション"),
        L("控制画面顶部和底部的暗色压边渐变滤镜。", "控制畫面頂部和底部的暗色壓邊漸層濾鏡。", "Controls horizontal and vertical dark edge gradients.", "画面上下端の暗色グラデーションを制御します。"),
    ),
    "color_filter": (
        L("去黄滤镜（色彩校正）", "去黃濾鏡（色彩校正）", "Color Filter (De-Yellow)", "カラーフィルタ（黄味補正）"),
        L("减轻画面原有的偏黄/暖色滤镜，使昼夜色彩更中性自然。", "減輕畫面原有的偏黃/暖色濾鏡，使晝夜色彩更中性自然。", "Reduces the game's warm yellow tint for cleaner neutral colors.", "画面の黄色みを抑え、自然な色合いに補正します。"),
    ),

    # ---- Textures / Detail / Weather / Memory ----
    "texture_filtering": (
        L("各向异性过滤", "各向異性過濾", "Anisotropic Filtering", "異方性フィルタリング"),
        L("提高斜视角地面与建筑纹理清晰度（推荐 8x 或 16x，性能影响极小）。", "提高斜視角地面與建築紋理清晰度（推薦 8x 或 16x，效能影響極小）。", "Sharpens textures viewed at oblique angles (16x recommended).", "斜めから見た地面や建物のテクスチャ鮮明度を高めます。"),
    ),
    "anisotropic_filtering": (
        L("各向异性过滤", "各向異性過濾", "Anisotropic Filtering", "異方性フィルタリング"),
        L("强制覆盖游戏纹理采样的各向异性过滤倍率，改善远景路面模糊。", "強制覆蓋遊戲紋理取樣的各向異性過濾倍率，改善遠景路面模糊。", "Overrides texture anisotropic filtering level for sharper road surfaces.", "テクスチャの異方性フィルタリング倍率を設定します。"),
    ),
    "texture_sharpness": (
        L("纹理锐利度", "紋理銳利度", "Texture Sharpness", "テクスチャシャープネス"),
        L("控制纹理细节清晰度与细碎高频图案的闪烁抑制平衡。", "控制紋理細節清晰度與細碎高頻圖案的閃爍抑制平衡。", "Balances texture crispness against fine-pattern shimmering.", "テクスチャの鮮明さと細部のちらつき抑制のバランスを調整します。"),
    ),
    "texture_cache": (
        L("纹理缓存上限", "紋理快取上限", "Texture Cache Cap", "テクスチャキャッシュ上限"),
        L("限制驻留显存中的流式纹理缓存上限，低显存显卡可设为 2–4 GB。", "限制駐留顯存中的串流紋理快取上限，低顯存顯卡可設為 2–4 GB。", "Caps resident streamed texture cache size to help lower-VRAM GPUs.", "VRAM 内のストリーミングテクスチャ上限を制限します。"),
    ),
    "kept_mips": (
        L("常驻纹理 Mip 缓存", "常駐紋理 Mip 快取", "Kept Texture Mips", "常駐テクスチャ Mip"),
        L("在内存中保留最近卸下的高清 Mip 贴图，减少转头时的贴图重新加载。", "在記憶體中保留最近卸下的高畫質 Mip 貼圖，減少轉頭時的貼圖重新載入。", "Keeps recently evicted high-res texture mips in RAM to prevent pop-in.", "高解像度テクスチャのミップを保持し読み込み遅延を減らします。"),
    ),
    "memory_saver": (
        L("省显存模式", "省顯存模式", "Memory Saver", "省 VRAM モード"),
        L("在 8 GB 及以下显存显卡上自动收紧缓冲与贴图驻留策略，防爆显存。", "在 8 GB 及以下顯存顯卡上自動收緊緩衝與貼圖駐留策略，防爆顯存。", "Tightens VRAM residency budgets on 8 GB and smaller GPUs.", "8 GB 以下の GPU で VRAM 消費を抑えて安定化します。"),
    ),
    "small_card": (
        L("小显存显卡优化", "小顯存顯卡最佳化", "Small VRAM Card Mode", "少 VRAM カード向け最適化"),
        L("针对 6–8 GB 显存显卡自动启用保守的流式预算与显存回收。", "針對 6–8 GB 顯存顯卡自動啟用保守的串流預算與顯存回收。", "Enables conservative VRAM streaming budgets for 6–8 GB GPUs.", "6〜8 GB VRAM 環境向けの省メモリ設定を有効にします。"),
    ),
    "heap_ahead": (
        L("显存堆预分配", "顯存堆預分配", "Heap Pre-Allocation", "ヒープ事前確保"),
        L("提前向驱动申请常用显存堆以减少游玩途中的分配卡顿。", "提前向驅動申請常用顯存堆以減少遊玩途中的分配卡頓。", "Pre-allocates GPU heaps ahead of gameplay to reduce allocation hitches.", "プレイ中の割り当てカクつきを減らすため GPU ヒープを事前確保します。"),
    ),
    "tree_distance": (
        L("树木细节距离", "樹木細節距離", "Tree Detail Distance", "木々の描画距離"),
        L("扩大远景树木与灌木保持高精度模型的渲染距离倍率。", "擴大遠景樹木與灌木保持高精度模型的渲染距離倍率。", "Extends the draw distance where trees and foliage keep full detail.", "遠景の木々が高精細モデルを維持する距離倍率を設定します。"),
    ),
    "draw_scale": (
        L("世界绘制距离倍率", "世界繪製距離倍率", "World Draw Distance Scale", "ワールド描画距離倍率"),
        L("缩放场景物体与建筑的整体绘制距离（降低可大幅减轻 CPU 负担）。", "縮放場景物體與建築的整體繪製距離（降低可大幅減輕 CPU 負擔）。", "Scales global world draw distance; lower values ease CPU load.", "建物やオブジェクトの描画距離倍率を調整します。"),
    ),
    "graphics": (
        L("全局画质预设", "全域畫質預設", "Graphics Preset", "グラフィックプリセット"),
        L("一键套用端口内置的整体画质档位（默认 / 超高 / 性能 / 低）。", "一鍵套用連接埠內建的整體畫質檔位（預設 / 超高 / 效能 / 低）。", "Applies the port's built-in overall graphics preset.", "ポート内蔵の総合グラフィックプリセットを適用します。"),
    ),
    "weather": (
        L("动态天气修复", "動態天氣修復", "Weather System Mode", "天候システム"),
        L("控制自由漫游时的天气循环修复与变化丰富度。", "控制自由漫遊時的天氣循環修復與變化豐富度。", "Controls free-roam weather cycle fix and variation mode.", "フリーローム時の天候サイクル修正を制御します。"),
    ),
    "weather_variety": (
        L("天气变化频率", "天氣變化頻率", "Weather Variety", "天候変化の多様性"),
        L("调节自由漫游中晴、雨、雾、风暴等天气切换的丰富程度。", "調節自由漫遊中晴、雨、霧、風暴等天氣切換的豐富程度。", "Adjusts how varied weather transitions are during free roam.", "フリーローム中の天候変化のバリエーションを調整します。"),
    ),
    "weather_rain_sky": (
        L("雨天天空光照修复", "雨天天空光照修復", "Rainy Sky Lighting Fix", "雨天スカイ照明修正"),
        L("修复雨天场景下天空与云层光照过亮或异常断层。", "修復雨天場景下天空與雲層光照過亮或異常斷層。", "Fixes sky and cloud lighting consistency during rainy weather.", "雨天時の空と雲のライティングを自然に補正します。"),
    ),
    "particle_lighting_quality": (
        L("粒子光照质量", "粒子光照品質", "Particle Lighting Quality", "パーティクル照明品質"),
        L("控制烟雾、爆炸与火花等粒子特效的光照着色精度。", "控制煙霧、爆炸與火花等粒子特效的光照著色精度。", "Controls lighting precision for smoke, sparks, and particle effects.", "煙や爆発などのパーティクル照明品質を設定します。"),
    ),
    "volumetrics_raymarch_quality": (
        L("体积雾光线步进质量", "體積霧光線步進品質", "Volumetrics Raymarch Quality", "ボリュメトリックレイマーチ品質"),
        L("控制体积云与体积雾的光线步进采样密度。", "控制體積雲與體積霧的光線步進取樣密度。", "Controls raymarching sample quality for volumetric fog and clouds.", "ボリュメトリック霧・雲のレイマーチ品質を設定します。"),
    ),

    # ---- Camera / FOV ----
    "fov": (
        L("全局视野倍率（FOV）", "全域視野倍率（FOV）", "Field of View Scale", "視野角倍率（FOV）"),
        L("按百分比整体缩放镜头视野宽度（默认 100%）。", "按百分比整體縮放鏡頭視野寬度（預設 100%）。", "Scales camera field of view as a percentage of default (100%).", "カメラ視野角を既定値に対する倍率で調整します（既定 100%）。"),
    ),
    "first_person_fov": (
        L("第一人称视野角度（FOV）", "第一人稱視野角度（FOV）", "First-Person FOV", "一人称視野角（FOV）"),
        L("第一人称视角下的水平视野角度（60°–120°，留空跟随游戏）。", "第一人稱視角下的水平視野角度（60°–120°，留空跟隨遊戲）。", "Horizontal field of view in first-person mode (60°–120°).", "一人称視点の水平視野角（60°〜120°）。"),
    ),
    "fov_on_foot": (
        L("步行视野角度（FOV）", "步行視野角度（FOV）", "On-Foot FOV", "徒歩時 FOV"),
        L("角色步行时的水平视野角度（70°–140°）。", "角色步行時的水平視野角度（70°–140°）。", "Horizontal camera field of view while on foot (70°–140°).", "徒歩移動時の水平視野角（70°〜140°）。"),
    ),
    "fov_vehicle": (
        L("载具视野角度（FOV）", "載具視野角度（FOV）", "Vehicle FOV", "乗車時 FOV"),
        L("驾驶车辆或船只时的水平视野角度（70°–140°）。", "駕駛車輛或船隻時的水平視野角度（70°–140°）。", "Horizontal camera field of view while driving vehicles (70°–140°).", "運転・搭乗時の水平視野角（70°〜140°）。"),
    ),
    "fov_first_on_foot": (
        L("第一人称步行视野（FOV）", "第一人稱步行視野（FOV）", "First-Person On-Foot FOV", "一人称・徒歩 FOV"),
        L("第一人称步行状态下的水平视野角度（80°–120°）。", "第一人稱步行狀態下的水平視野角度（80°–120°）。", "Horizontal FOV for first-person view on foot (80°–120°).", "一人称・徒歩時の水平視野角（80°〜120°）。"),
    ),
    "fov_first_vehicle": (
        L("第一人称载具视野（FOV）", "第一人稱載具視野（FOV）", "First-Person Vehicle FOV", "一人称・乗車 FOV"),
        L("第一人称驾驶载具时的水平视野角度（80°–120°）。", "第一人稱駕駛載具時的水平視野角度（80°–120°）。", "Horizontal FOV for first-person view inside vehicles (80°–120°).", "一人称・運転時の水平視野角（80°〜120°）。"),
    ),
    "fov_third_on_foot": (
        L("第三人称步行视野（FOV）", "第三人稱步行視野（FOV）", "Third-Person On-Foot FOV", "三人称・徒歩 FOV"),
        L("第三人称步行状态下的水平视野角度（80°–120°）。", "第三人稱步行狀態下的水平視野角度（80°–120°）。", "Horizontal FOV for third-person view on foot (80°–120°).", "三人称・徒歩時の水平視野角（80°〜120°）。"),
    ),
    "fov_third_vehicle": (
        L("第三人称载具视野（FOV）", "第三人稱載具視野（FOV）", "Third-Person Vehicle FOV", "三人称・乗車 FOV"),
        L("第三人称驾驶载具时的水平视野角度（80°–120°）。", "第三人稱駕駛載具時的水平視野角度（80°–120°）。", "Horizontal FOV for third-person view in vehicles (80°–120°).", "三人称・運転時の水平視野角（80°〜120°）。"),
    ),
    "first_person_on_foot": (
        L("步行第一人称视角", "步行第一人稱視角", "First-Person On Foot", "徒歩時の一人称視点"),
        L("单独开启角色步行时的第一人称视角。", "單獨開啟角色步行時的第一人稱視角。", "Enables first-person camera while walking on foot.", "徒歩時に一人称視点を有効にします。"),
    ),
    "first_person_vehicle": (
        L("载具第一人称视角", "載具第一人稱視角", "First-Person in Vehicle", "乗車時の一人称視点"),
        L("单独开启驾驶载具时的第一人称车内视角。", "單獨開啟駕駛載具時的第一人稱車內視角。", "Enables first-person camera while driving vehicles.", "運転時に一人称視点を有効にします。"),
    ),

    # ---- Controls / DualSense / Input ----
    "ds_haptics": (
        L("DualSense USB 触觉反馈", "DualSense USB 觸覺回饋", "DualSense USB Haptics", "DualSense USB ハプティクス"),
        L("将游戏 PadHaptics 音频通道路由到 DualSense 有线触觉致动器。", "將遊戲 PadHaptics 音訊通道路由到 DualSense 有線觸覺致動器。", "Routes game PadHaptics audio directly to DualSense USB actuators.", "ゲームの触覚オーディオを DualSense USB アクチュエーターへ送ります。"),
    ),
    "ds_haptics_volume": (
        L("DualSense 触觉反馈强度", "DualSense 觸覺回饋強度", "DualSense Haptics Strength", "DualSense ハプティクス強度"),
        L("调节 DualSense 触觉马达的整体振动力度。", "調節 DualSense 觸覺馬達的整體振動力度。", "Adjusts DualSense haptic actuator intensity.", "DualSense ハプティクスの強さを調整します。"),
    ),
    "haptics_gain": (
        L("DualSense 触觉增益（dB）", "DualSense 觸覺增益（dB）", "DualSense Haptics Gain (dB)", "DualSense ハプティクスゲイン（dB）"),
        L("以分贝为单位调节 USB DualSense 触觉音频增益（默认 +8 dB）。", "以分貝為單位調節 USB DualSense 觸覺音訊增益（預設 +8 dB）。", "Adjusts USB DualSense PadHaptics audio gain in dB (default +8 dB).", "USB DualSense 触覚ゲイン（dB）を調整します（既定 +8 dB）。"),
    ),
    "ds_lightbar": (
        L("DualSense 灯条颜色", "DualSense 燈條顏色", "DualSense Light Bar", "DualSense ライトバー"),
        L("控制 DualSense 手柄 LED 灯条：跟随游戏警灯/动态效果、固定色或关闭。", "控制 DualSense 手把 LED 燈條：跟隨遊戲警燈/動態效果、固定色或關閉。", "Controls the DualSense LED light bar (dynamic game colors, fixed, or off).", "DualSense ライトバーの色（ゲーム連動 / 固定色 / オフ）を設定します。"),
    ),
    "controller_light_bar": (
        L("手柄灯条模式", "手把燈條模式", "Controller Light Bar", "コントローラーライトバー"),
        L("设置 DualSense / DualShock 手柄灯条显示模式。", "設定 DualSense / DualShock 手把燈條顯示模式。", "Controls LED light bar behavior on PlayStation controllers.", "PlayStation コントローラーのライトバー動作を設定します。"),
    ),
    "ds_trigger_strength": (
        L("DualSense 自适应扳机强度", "DualSense 自適應扳機強度", "DualSense Trigger Intensity", "DualSense アダプティブトリガー強度"),
        L("实时调节 DualSense L2/R2 自适应扳机阻力强度（强 / 中 / 弱 / 关）。", "即時調節 DualSense L2/R2 自適應扳機阻力強度（強 / 中 / 弱 / 關）。", "Scales DualSense adaptive trigger resistance (Strong / Medium / Weak / Off).", "DualSense アダプティブトリガーの抵抗強度を調整します。"),
    ),
    "ds_speaker": (
        L("DualSense 手柄扬声器", "DualSense 手把揚聲器", "DualSense Speaker", "DualSense スピーカー"),
        L("启用 DualSense 内置扬声器播放通话与无线电音效。", "啟用 DualSense 內建揚聲器播放通話與無線電音效。", "Routes phone and radio audio through the DualSense controller speaker.", "通話や無線の音声を DualSense 内蔵スピーカーから再生します。"),
    ),
    "ds_speaker_volume": (
        L("DualSense 扬声器音量", "DualSense 揚聲器音量", "DualSense Speaker Volume", "DualSense スピーカー音量"),
        L("调节 DualSense 手柄内置扬声器的播放音量。", "調節 DualSense 手把內建揚聲器的播放音量。", "Adjusts DualSense controller speaker volume.", "DualSense 内蔵スピーカーの音量を調整します。"),
    ),
    "ds_police_radio": (
        L("DualSense 警用无线电播报", "DualSense 警用無線電播報", "DualSense Police Radio", "DualSense 警察無線"),
        L("将警用无线电语音分流至 DualSense 手柄扬声器。", "將警用無線電語音分流至 DualSense 手把揚聲器。", "Routes police radio chatter to the DualSense controller speaker.", "警察無線の音声を DualSense スピーカーへ出力します。"),
    ),
    "left_stick_sensitivity": (
        L("左摇杆灵敏度", "左搖桿靈敏度", "Left Stick Sensitivity", "左スティック感度"),
        L("调整左摇杆移动与转向输入响应幅度（25%–200%）。", "調整左搖桿移動與轉向輸入回應幅度（25%–200%）。", "Adjusts left analog stick sensitivity (25%–200%).", "左スティックの入力感度を調整します（25%〜200%）。"),
    ),
    "left_stick_curve": (
        L("左摇杆响应曲线", "左搖桿回應曲線", "Left Stick Curve", "左スティックカーブ"),
        L("选择左摇杆映射曲线：线性或二次曲线（小幅推动更细腻）。", "選擇左搖桿映射曲線：線性或二次曲線（小幅推動更細膩）。", "Chooses linear or quadratic response curve for the left stick.", "左スティックの入力カーブ（リニア / 二次曲線）を選択します。"),
    ),
    "right_stick_sensitivity": (
        L("右摇杆灵敏度", "右搖桿靈敏度", "Right Stick Sensitivity", "右スティック感度"),
        L("调整右摇杆视角与瞄准输入响应幅度（25%–200%）。", "調整右搖桿視角與瞄準輸入回應幅度（25%–200%）。", "Adjusts right analog stick camera sensitivity (25%–200%).", "右スティックのカメラ感度を調整します（25%〜200%）。"),
    ),
    "right_stick_curve": (
        L("右摇杆响应曲线", "右搖桿回應曲線", "Right Stick Curve", "右スティックカーブ"),
        L("选择右摇杆映射曲线：线性或二次曲线（微调瞄准更稳）。", "選擇右搖桿映射曲線：線性或二次曲線（微調瞄準更穩）。", "Chooses linear or quadratic response curve for the right stick.", "右スティックの入力カーブ（リニア / 二次曲線）を選択します。"),
    ),
    "swap_face_buttons": (
        L("对调手柄确认/取消键", "對調手把確認/取消鍵", "Swap Face Buttons", "決定/キャンセルボタン入替"),
        L("交换手柄 A/B（×/○）布局，适配日版或任天堂手柄习惯。", "交換手把 A/B（×/○）佈局，適配日版或任天堂手把習慣。", "Swaps A/B (Cross/Circle) face button mapping.", "A/B（×/○）ボタンの配置を入れ替えます。"),
    ),
    "pad_rumble": (
        L("手柄震动", "手把震動", "Controller Rumble", "コントローラー振動"),
        L("开启或关闭手柄握把与扳机震动马达。", "開啟或關閉手把握把與扳機震動馬達。", "Enables or disables controller vibration motors.", "コントローラーの振動モーターを有効/無効にします。"),
    ),
    "pad_vibration": (
        L("手柄震动强度", "手把震動強度", "Controller Vibration Strength", "コントローラー振動強度"),
        L("按百分比缩放手柄震动反馈力度（关闭至 100%）。", "按百分比縮放手把震動回饋力度（關閉至 100%）。", "Scales gamepad vibration strength from Off to 100%.", "コントローラー振動の強さを割合で調整します。"),
    ),
    "pad_first_person_hold": (
        L("手柄长按切换第一人称", "手把長按切換第一人稱", "Gamepad Hold for First-Person", "コントローラー長押し一人称切替"),
        L("允许在手柄上长按视角键快捷切换第一人称。", "允許在手把上長按視角鍵快捷切換第一人稱。", "Allows holding the camera button on a gamepad to toggle first-person view.", "コントローラーのカメラボタン長押しで一人称を切り替えます。"),
    ),
    "pad_hides_cursor": (
        L("使用手柄时隐藏鼠标指针", "使用手把時隱藏滑鼠指標", "Hide Cursor on Gamepad", "コントローラー使用時にカーソル非表示"),
        L("检测到手柄输入时自动隐藏桌面鼠标光标。", "偵測到手把輸入時自動隱藏桌面滑鼠游標。", "Automatically hides the mouse cursor when gamepad input is active.", "コントローラー入力時にマウスカーソルを自動非表示にします。"),
    ),
    "pad_ignores_keyboard": (
        L("手柄模式下忽略键盘输入", "手把模式下忽略鍵盤輸入", "Ignore Keyboard with Gamepad", "コントローラー時にキーボード無視"),
        L("使用手柄游玩时屏蔽意外触碰的键盘与鼠标输入。", "使用手把遊玩時屏蔽意外觸碰的鍵盤與滑鼠輸入。", "Ignores accidental keyboard/mouse input while playing with a gamepad.", "コントローラー操作中の誤入力を防ぐためキーボード入力を無視します。"),
    ),
    "key_icons": (
        L("按键图标风格", "按鍵圖示風格", "Button Icon Prompts", "ボタンアイコン表示"),
        L("选择游戏内提示图标样式（自动 / Xbox / PlayStation / 键盘）。", "選擇遊戲內提示圖示樣式（自動 / Xbox / PlayStation / 鍵盤）。", "Selects on-screen button prompt glyphs (Auto, Xbox, PlayStation, or Keyboard).", "画面上のボタンガイド表示スタイルを選択します。"),
    ),
    "true_keys": (
        L("原生 PC 键鼠增强（TrueKeys）", "原生 PC 鍵鼠增強（TrueKeys）", "TrueKeys Input", "TrueKeys 入力拡張"),
        L("启用内置 TrueKeys 键鼠操作适配，改善步行与载具控制手感。", "啟用內建 TrueKeys 鍵鼠操作適配，改善步行與載具控制手感。", "Enables built-in TrueKeys keyboard & mouse enhancements.", "内蔵の TrueKeys キーボード＆マウス拡張を有効にします。"),
    ),
    "mouse_capture": (
        L("窗口鼠标捕获", "視窗滑鼠擷取", "Mouse Capture", "マウスキャプチャ"),
        L("游戏处于前台时自动锁定鼠标在窗口内，避免多屏移出。", "遊戲處於前景時自動鎖定滑鼠在視窗內，避免多螢幕移出。", "Locks the mouse cursor inside the active game window.", "アクティブ時にマウスカーソルをゲームウィンドウ内に固定します。"),
    ),
    "vehicle_camera": (
        L("载具镜头自动回正", "載具鏡頭自動回正", "Vehicle Camera Auto-Center", "乗車カメラ自動中央戻し"),
        L("驾驶时鼠标移动镜头后是否自动回正至车尾正后方。", "駕駛時滑鼠移動鏡頭後是否自動回正至車尾正後方。", "Controls whether the driving camera re-centers behind the vehicle.", "運転中にカメラが自動で車体後方へ戻る動作を制御します。"),
    ),
    "flight_mouse": (
        L("飞行载具鼠标操控", "飛行載具滑鼠操控", "Mouse Flight Controls", "マウス飛行操作"),
        L("在飞机与直升机驾驶座上使用鼠标控制俯仰与横滚。", "在飛機與直升機駕駛座上使用滑鼠控制俯仰與橫滾。", "Uses mouse movement for aircraft pitch and roll in the pilot seat.", "航空機の操縦時にマウスでピッチとロールを操作します。"),
    ),
    "scroll_scope_zoom": (
        L("滚轮调节瞄准镜缩放", "滾輪調節瞄準鏡縮放", "Scroll Wheel Scope Zoom", "ホイールでスコープ拡大縮小"),
        L("开镜瞄准时允许用鼠标滚轮缩放狙击镜倍率。", "開鏡瞄準時允許用滑鼠滾輪縮放狙擊鏡倍率。", "Uses the mouse scroll wheel to zoom rifle scopes while aiming.", "エイム中にマウスホイールでスコープ倍率を調整します。"),
    ),
    "sprint_mode": (
        L("冲刺按键方式", "衝刺按鍵方式", "Sprint Mode", "ダッシュ操作方式"),
        L("选择手柄步行冲刺的触发方式（点按 / 长按 / 按下摇杆）。", "選擇手把步行衝刺的觸發方式（點按 / 長按 / 按下搖桿）。", "Selects how sprinting is triggered on controller.", "コントローラーでのダッシュ入力方法を選択します。"),
    ),
    "stick_look_speed": (
        L("摇杆视角旋转速度", "搖桿視角旋轉速度", "Stick Look Speed", "スティック視点速度"),
        L("调节手柄右摇杆转动镜头的整体倍率（0.5x–2x）。", "調節手把右搖桿轉動鏡頭的整體倍率（0.5x–2x）。", "Multiplier for gamepad right-stick camera turn speed (0.5x–2x).", "右スティックのカメラ回転速度倍率を調整します。"),
    ),
    "wheel_weapon_switch": (
        L("滚轮切换武器", "滾輪切換武器", "Scroll Wheel Weapon Switch", "ホイール武器切替"),
        L("允许使用鼠标滚轮快速切换随身武器。", "允許使用滑鼠滾輪快速切換隨身武器。", "Allows switching weapons using the mouse scroll wheel.", "マウスホイールでの武器切り替えを有効にします。"),
    ),

    # ---- Menu / Overlay / Diagnostics / System ----
    "menu_background": (
        L("F10 菜单背景风格", "F10 選單背景風格", "F10 Menu Background", "F10 メニュー背景"),
        L("自定义游戏内 F10 设置菜单的背景底色或透明样式。", "自訂遊戲內 F10 設定選單的背景底色或透明樣式。", "Customizes the in-game F10 overlay menu backdrop.", "ゲーム内 F10 メニューの背景スタイルを選択します。"),
    ),
    "menu_color": (
        L("F10 菜单强调色", "F10 選單強調色", "F10 Menu Accent Color", "F10 メニューアクセント色"),
        L("选择游戏内 F10 设置菜单的高亮强调色。", "選擇遊戲內 F10 設定選單的高亮強調色。", "Selects the accent highlight color for the in-game F10 menu.", "ゲーム内 F10 メニューの強調色を選択します。"),
    ),
    "menu_opacity": (
        L("F10 菜单不透明度", "F10 選單不透明度", "F10 Menu Opacity", "F10 メニュー不透明度"),
        L("调节 F10 设置菜单面板背景的不透明程度（40%–100%）。", "調節 F10 設定選單面板背景的不透明程度（40%–100%）。", "Adjusts background opacity of the in-game F10 menu (40%–100%).", "F10 メニュー背景の不透明度を調整します（40%〜100%）。"),
    ),
    "menu_size": (
        L("F10 菜单缩放大小", "F10 選單縮放大小", "F10 Menu Scale", "F10 メニューサイズ"),
        L("缩放游戏内 F10 设置面板的文字与控件大小。", "縮放遊戲內 F10 設定面板的文字與控制項大小。", "Scales the size of the in-game F10 settings menu.", "ゲーム内 F10 メニューの表示倍率を調整します。"),
    ),
    "f10_opacity": (
        L("F10 面板不透明度", "F10 面板不透明度", "F10 Panel Opacity", "F10 パネル不透明度"),
        L("调节 F10 菜单背景不透明度，方便对照游戏实时画面。", "調節 F10 選單背景不透明度，方便對照遊戲即時畫面。", "Adjusts F10 overlay opacity so the live game remains visible behind it.", "ゲーム画面を見ながら調整できるよう F10 背景の不透明度を変えます。"),
    ),
    "f10_size": (
        L("F10 面板缩放", "F10 面板縮放", "F10 Panel Scale", "F10 パネル倍率"),
        L("调节 F10 游戏内菜单的整体界面缩放百分比。", "調節 F10 遊戲內選單的整體介面縮放百分比。", "Scales the F10 in-game menu dimensions.", "F10 ゲーム内メニューの全体サイズを調整します。"),
    ),
    "overlay_style": (
        L("性能浮层样式", "效能浮層樣式", "Overlay Style", "オーバーレイ様式"),
        L("选择 F9 性能浮层的布局风格（简洁 / 经典）。", "選擇 F9 效能浮層的佈局風格（簡潔 / 經典）。", "Selects between Quick and Classic F9 performance overlay styles.", "F9 パフォーマンス表示のレイアウト様式を選択します。"),
    ),
    "fsr4_model": (
        L("FSR 4 模型", "FSR 4 模型", "FSR 4 Model", "FSR 4 モデル"),
        L("选择 FSR 4 使用的模型，如 INT8、RDNA 2 兼容版或轻量版。", "選擇 FSR 4 使用的模型，例如 INT8、RDNA 2 相容版或輕量版。", "Choose the FSR 4 model, including INT8, the RDNA 2 compatibility variant or Lite.", "FSR 4 で使用するモデルを INT8、RDNA 2 互換版、軽量版などから選択します。"),
    ),
    "panel_color": (
        L("性能面板背景色", "效能面板背景色", "Panel Background Color", "パネル背景色"),
        L("选择 F9 性能监控面板的背景颜色主题。", "選擇 F9 效能監控面板的背景顏色主題。", "Selects the background color behind F9 performance panels.", "F9 パフォーマンスパネルの背景色を選択します。"),
    ),
    "panel_opacity": (
        L("性能面板不透明度", "效能面板不透明度", "Panel Background Opacity", "パネル不透明度"),
        L("调节 F9 性能监控面板背景的不透明度百分比。", "調節 F9 效能監控面板背景的不透明度百分比。", "Adjusts background opacity of medium and large F9 panels.", "F9 パフォーマンスパネル背景の不透明度を調整します。"),
    ),
    "panel_small_detail": (
        L("精简面板显示帧时间与 1% Low", "精簡面板顯示幀時間與 1% Low", "Compact Panel Frame Time & 1% Low", "小型パネルにフレーム時間と 1% Low 表示"),
        L("在小号 F9 性能浮层中追加显示帧时间与 1% 低帧数据。", "在小號 F9 效能浮層中追加顯示幀時間與 1% 低幀資料。", "Shows frame time and 1% low FPS beside the FPS counter on the compact panel.", "小型 F9 パネルにフレーム時間と 1% Low を追加表示します。"),
    ),
    "perf_warnings": (
        L("顶部性能瓶颈提示卡片", "頂部效能瓶頸提示卡片", "Performance Warning Cards", "パフォーマンス警告カード"),
        L("当显存、内存、CPU 或磁盘缓存出现瓶颈时在顶部弹出简短提示。", "當顯存、記憶體、CPU 或磁碟快取出現瓶頸時在頂部彈出簡短提示。", "Shows brief top-of-screen warnings when VRAM, RAM, CPU, or disk bottlenecks occur.", "VRAM・メモリ・CPU・キャッシュのボトルネック発生時に警告を表示します。"),
    ),
    "intro_video": (
        L("播放开场影片", "播放開場影片", "Play Intro Video", "イントロ動画を再生"),
        L("控制启动游戏时是否播放开场动画视频（关闭可更快进主菜单）。", "控制啟動遊戲時是否播放開場動畫影片（關閉可更快進主選單）。", "Controls whether the opening intro movie plays at startup.", "起動時にイントロムービーを再生するかどうか設定します。"),
    ),
    "bundle_config": (
        L("故障报告附带配置文件", "故障報告附帶設定檔", "Include Config in Bug Reports", "不具合報告に設定を含める"),
        L("按快捷键生成诊断压缩包时自动附带脱敏后的端口配置文件。", "按快捷鍵生成診斷壓縮包時自動附帶脫敏後的連接埠設定檔。", "Includes sanitized settings files when generating diagnostic bundles.", "診断レポート作成時に設定ファイルを同梱します。"),
    ),
    "bundle_save": (
        L("故障报告附带存档", "故障報告附帶存檔", "Include Save in Bug Reports", "不具合報告にセーブを含める"),
        L("生成故障诊断压缩包时一并附带当前存档槽位（默认关闭）。", "生成故障診斷壓縮包時一併附帶目前存檔槽位（預設關閉）。", "Optionally attaches the active save slot to bug report bundles (off by default).", "診断レポート作成時にセーブデータを同梱します（既定オフ）。"),
    ),
    "bundle_screenshot": (
        L("故障报告附带截图", "故障報告附帶截圖", "Include Screenshot in Bug Reports", "不具合報告にスクリーンショットを含める"),
        L("生成故障诊断压缩包时自动截取当前画面附入报告。", "生成故障診斷壓縮包時自動擷取目前畫面附入報告。", "Captures a screenshot automatically when generating bug report bundles.", "診断レポート作成時に現在の画面スクリーンショットを同梱します。"),
    ),
    "menu_key": (
        L("游戏内菜单快捷键", "遊戲內選單快速鍵", "In-Game Menu Key", "ゲーム内メニューキー"),
        L("设置呼出游戏内设置菜单的功能键（默认 F10）。", "設定呼出遊戲內設定選單的功能鍵（預設 F10）。", "Hot-key that opens the in-game settings menu (default F10).", "ゲーム内設定メニューを開くキー（既定 F10）。"),
    ),
    "first_person_key": (
        L("第一人称切换快捷键", "第一人稱切換快速鍵", "First-Person Toggle Key", "一人称切替キー"),
        L("设置游戏内快捷切换第一人称视角的功能键（默认 F7）。", "設定遊戲內快捷切換第一人稱視角的功能鍵（預設 F7）。", "Hot-key that toggles first-person view in game (default F7).", "ゲーム内で一人称視点を切り替えるキー（既定 F7）。"),
    ),
    "perf_overlay": (
        L("启动时性能面板档位", "啟動時效能面板檔位", "Startup Performance Panel", "起動時パフォーマンスパネル"),
        L("指定游戏启动后默认显示的 F9 性能面板大小。", "指定遊戲啟動後預設顯示的 F9 效能面板大小。", "Initial size of the F9 performance overlay at game launch.", "起動時に表示する F9 パフォーマンスパネルの初期サイズ。"),
    ),
    # ---- Additional Launcher / Engine ENV Options ----
    "vodka_pt_full": (
        L("完整路径追踪模式", "完整路徑追蹤模式", "Full Path Tracing Mode", "フルパストレーシング"),
        L("开启 Vodka Continued 实验性完整路径追踪渲染通道（高配 RTX 专属）。", "開啟 Vodka Continued 實驗性完整路徑追蹤渲染通道（高配 RTX 專屬）。", "Enables full experimental Path Tracing mode in Vodka Continued (high-end RTX).", "Vodka Continued の実験的フルパストレーシングを有効にします。"),
    ),
    "resizable_bar": (
        L("Resizable BAR 优化", "Resizable BAR 最佳化", "Resizable BAR Optimization", "Resizable BAR 最適化"),
        L("显式控制是否启用大显存映射 BAR 优化（默认自动检测）。", "顯式控制是否啟用大顯存映射 BAR 最佳化（預設自動偵測）。", "Controls Resizable BAR / GPU upload heap optimization.", "Resizable BAR による GPU アップロード最適化を制御します。"),
    ),
    "steadier_sound": (
        L("稳定音频时钟", "穩定音訊時鐘", "Steadier Audio Pacing", "音声タイミング安定化"),
        L("改善高负载或帧率波动时的音频爆音与断续现象。", "改善高負載或幀率波動時的音訊爆音與斷續現象。", "Stabilizes audio pacing during heavy CPU load or frame drops.", "高負荷時やフレーム低下時の音切れ・ノイズを軽減します。"),
    ),
    "gpu_crash_diag": (
        L("显卡崩溃诊断（DRED）", "顯卡崩潰診斷（DRED）", "GPU Crash Diagnostics (DRED)", "GPU クラッシュ診断（DRED）"),
        L("启用 D3D12 DRED 跟踪以定位 0x887A0005 设备重置原因（略有性能损耗）。", "啟用 D3D12 DRED 追蹤以定位 0x887A0005 裝置重設原因（略有效能損耗）。", "Enables D3D12 DRED breadcrumbs for diagnosing GPU device-removed crashes.", "D3D12 DRED を有効化し GPU デバイスロストの原因調査に役立てます。"),
    ),
    "view_residency": (
        L("显存视图驻留优化", "顯存視圖駐留最佳化", "View Residency Optimization", "ビュー常駐最適化"),
        L("优化 AMD 显卡上的纹理与渲染视图显存驻留策略。", "最佳化 AMD 顯卡上的紋理與渲染視圖顯存駐留策略。", "Optimizes texture and view VRAM residency management on Radeon GPUs.", "Radeon GPU でのテクスチャ・ビュー VRAM 常駐を最適化します。"),
    ),
    "smart_trim": (
        L("智能显存回收（Smart Trim）", "智慧顯存回收（Smart Trim）", "Smart VRAM Trim", "スマート VRAM トリム"),
        L("在显存紧张时自动回收闲置资源，减少长时游玩掉帧与闪退。", "在顯存緊張時自動回收閒置資源，減少長時遊玩掉幀與閃退。", "Automatically trims idle VRAM allocations under memory pressure.", "VRAM 逼迫時に未使用リソースを自動回収して安定化します。"),
    ),
    "mouse_raw_thread": (
        L("独立原始鼠标输入线程", "獨立原始滑鼠輸入執行緒", "Dedicated Raw Mouse Thread", "専用 Raw マウススレッド"),
        L("在独立高优先级线程采样原始鼠标输入，减少高负载时视角卡顿。", "在獨立高優先權執行緒取樣原始滑鼠輸入，減少高負載時視角卡頓。", "Polls raw mouse input on a dedicated thread for smoother camera motion.", "専用スレッドで Raw マウス入力を処理し視点移動を滑らかにします。"),
    ),
    "allow_tearing": (
        L("允许画面撕裂（VRR / FreeSync / G-SYNC）", "允許畫面撕裂（VRR / FreeSync / G-SYNC）", "Allow Tearing (VRR)", "ティアリング許可（VRR）"),
        L("允许 DXGI 立即呈现以配合可变刷新率并降低垂直同步延迟。", "允許 DXGI 立即呈現以配合可變重新整理率並降低垂直同步延遲。", "Enables DXGI tearing support for VRR displays and lower latency.", "VRR ディスプレイ向けに DXGI ティアリング提示を許可します。"),
    ),
    "coroq_dlss_int8": (
        L("轻量 DLSS（RTX 20/30 INT8）", "輕量 DLSS（RTX 20/30 INT8）", "Lighter DLSS (RTX 20/30 INT8)", "軽量 DLSS（RTX 20/30 INT8）"),
        L("在 RTX 20/30 系显卡上以 INT8 精度运行 DLSS 与光线重建以显著提帧。", "在 RTX 20/30 系顯卡上以 INT8 精度執行 DLSS 與光線重建以顯著提幀。", "Runs DLSS / Ray Reconstruction in INT8 on RTX 20/30 cards for higher FPS.", "RTX 20/30 系向けに INT8 精度で DLSS / RR を高速化します。"),
    ),
    "coroq_gi_hold": (
        L("室内漫反射稳光（防闪烁）", "室內漫反射穩光（防閃爍）", "Steadier Bounced Light (GI Hold)", "間接光ホールド（ちらつき防止）"),
        L("稳定商店与室内货架的间接光照，大幅减轻全局光照闪烁。", "穩定商店與室內貨架的間接光照，大幅減輕全域光照閃爍。", "Holds interior bounced GI longer to reduce flicker on shelves and racks.", "屋内の間接光を安定化し、棚や衣類ラックのちらつきを抑えます。"),
    ),
    "coroq_rt_ultra": (
        L("解锁 Ultra 级光线追踪", "解鎖 Ultra 級光線追蹤", "Unlock Ultra Ray Tracing", "Ultra レイトレーシング解放"),
        L("允许全局光照与光追结构提升至 Ultra 档位（高显存占用）。", "允許全域光照與光追結構提升至 Ultra 檔位（高顯存佔用）。", "Unlocks Ultra ray-tracing and GI tiers (higher VRAM usage).", "Ultra グレードのレイトレーシングと GI を有効化します。"),
    ),
    "coroq_fg_auto": (
        L("自动帧生成保护", "自動幀生成保護", "Automatic Frame Generation", "自動フレーム生成"),
        L("基础帧率低于 30 FPS 时自动暂停帧生成，回升至 40 FPS 时恢复。", "基礎幀率低於 30 FPS 時自動暫停幀生成，回升至 40 FPS 時恢復。", "Suspends frame generation below 30 base FPS and resumes at 40 FPS.", "ベース FPS が 30 未満で自動一時停止し、40 で再開します。"),
    ),
    "coroq_menu_fg_pause": (
        L("游戏菜单内暂停帧生成", "遊戲選單內暫停幀生成", "Pause Frame-Gen in Menus", "メニュー内でフレーム生成一時停止"),
        L("打开地图、暂停菜单或设置界面时自动暂停帧生成，避免界面重影。", "開啟地圖、暫停選單或設定介面時自動暫停幀生成，避免介面重影。", "Pauses frame generation while game menus are open to prevent UI artifacts.", "ゲーム内メニュー表示中はフレーム生成を停止し残像を防ぎます。"),
    ),
    "coroq_xefg_mfg": (
        L("解锁 XeSS 帧生成 3x/4x（实验性）", "解鎖 XeSS 幀生成 3x/4x（實驗性）", "Unlock XeSS FG 3x/4x", "XeSS FG 3x/4x 解放（実験的）"),
        L("允许在 NVIDIA 与 AMD 显卡上使用 XeSS 帧生成 3x/4x 倍率。", "允許在 NVIDIA 與 AMD 顯卡上使用 XeSS 幀生成 3x/4x 倍率。", "Experimental 3x/4x XeSS frame generation unlock on supported GPUs.", "XeSS フレーム生成の 3x/4x 倍率を実験的に解放します。"),
    ),
    "coroq_cores": (
        L("CPU 核心调度策略", "CPU 核心排程策略", "CPU Core Placement", "CPU コア配置"),
        L("指定游戏主线程优先运行在性能核、主机拓扑还是交给系统自动调度。", "指定遊戲主執行緒優先執行在效能核、主機拓撲還是交給系統自動排程。", "Controls CPU core affinity strategy for game threads.", "ゲームスレッドの CPU コア割り当て方針を選択します。"),
    ),
    "coroq_ccd": (
        L("Ryzen 双 CCD 绑定策略", "Ryzen 雙 CCD 綁定策略", "Ryzen Dual-CCD Placement", "Ryzen デュアル CCD 配置"),
        L("双 CCD 锐龙（含 X3D）选择游戏集中单 CCD 或将帧线程分流至另一 CCD。", "雙 CCD 銳龍（含 X3D）選擇遊戲集中單 CCD 或將幀執行緒分流至另一 CCD。", "Controls thread pinning across dual-CCD AMD Ryzen / X3D processors.", "デュアル CCD Ryzen（X3D 含む）でのスレッド配置を選択します。"),
    ),
    "enginehook_fullscreen": (
        L("启动时无边框全屏", "啟動時無邊框全螢幕", "Start in Borderless Fullscreen", "ボーダーレスフルスクリーン起動"),
        L("游戏创建窗口时直接铺满整个屏幕（游戏中可按 F11 切换）。", "遊戲建立視窗時直接鋪滿整個螢幕（遊戲中可按 F11 切換）。", "Starts EngineHook in borderless fullscreen (F11 toggles in game).", "起動時にボーダーレスフルスクリーンにします（F11 で切替）。"),
    ),
    "enginehook_mnk": (
        L("键盘与鼠标支持", "鍵盤與滑鼠支援", "Keyboard & Mouse Support", "キーボード＆マウス対応"),
        L("同时启用键盘鼠标与手柄输入，关闭后仅响应手柄。", "同時啟用鍵盤滑鼠與手把輸入，關閉後僅回應手把。", "Enables keyboard & mouse alongside controllers; disable for gamepad only.", "キーボード＆マウス入力を有効にします（オフでコントローラー専用）。"),
    ),
    "enginehook_generic_pads": (
        L("通用第三方手柄支持", "通用第三方手把支援", "Generic USB/BT Controllers", "汎用コントローラー対応"),
        L("启用非 Xbox / 非 PlayStation 的通用 USB 与蓝牙手柄直读。", "啟用非 Xbox / 非 PlayStation 的通用 USB 與藍牙手把直讀。", "Enables direct input for USB and Bluetooth controllers beyond Xbox/PlayStation.", "Xbox・PlayStation 以外の汎用 USB / Bluetooth コントローラーを有効にします。"),
    ),
    "enginehook_speed_limiter": (
        L("DualSense 自适应限速扳机", "DualSense 自適應限速扳機", "Adaptive Trigger Speed Limiter", "アダプティブトリガー速度制限"),
        L("DualSense R2 扳机半程阻力点处自动保持道路巡航速度。", "DualSense R2 扳機半程阻力點處自動保持道路巡航速度。", "Holds road speed when holding DualSense R2 below the adaptive notch.", "DualSense の R2 半押し位置で道路巡航速度を維持します。"),
    ),
    "enginehook_rumble_gain": (
        L("手柄震动增益倍率", "手把震動增益倍率", "Controller Rumble Gain", "コントローラー振動ゲイン"),
        L("调整手柄握把马达震动强度倍率（0 至 2 倍）。", "調整手把握把馬達震動強度倍率（0 至 2 倍）。", "Scales grip vibration intensity from None to Twice normal.", "コントローラー振動の強さを倍率で調整します。"),
    ),
    "yukibare_ambient": (
        L("环境光增强总开关", "環境光增強總開關", "Ambient Lighting Enhancement", "環境光拡張"),
        L("启用 Yukibare 自研环境光与大气散射增强。", "啟用 Yukibare 自研環境光與大氣散射增強。", "Enables Yukibare custom ambient lighting enhancement.", "Yukibare 独自の環境光拡張を有効にします。"),
    ),
    "yukibare_ambient_air": (
        L("大气通透度增强", "大氣通透度增強", "Ambient Air Scattering", "大気散乱拡張"),
        L("调整户外远景大气与空气散射增强开关。", "調整戶外遠景大氣與空氣散射增強開關。", "Controls outdoor atmospheric air scattering enhancement.", "屋外の大気散乱表現を有効にします。"),
    ),
    "yukibare_ambient_area": (
        L("区域局部环境光", "區域局部環境光", "Ambient Area Lighting", "エリア環境光"),
        L("调整室内与街道局部环境光补光增强开关。", "調整室內與街道局部環境光補光增強開關。", "Controls local area ambient fill lighting enhancement.", "屋内や街路のローカル環境光補正を有効にします。"),
    ),
    "series_s_flag": (
        L("Xbox Series S 低显存模式", "Xbox Series S 低顯存模式", "Xbox Series S Mode", "Xbox Series S モード"),
        L("通过 --series-s 以 Series S 主机配置运行，适合 8 GB 及以下显存显卡。", "透過 --series-s 以 Series S 主機設定執行，適合 8 GB 及以下顯存顯卡。", "Launches with --series-s profile for lower VRAM usage on 8 GB GPUs.", "--series-s で起動し VRAM 消費を抑えます（8 GB 以下向け）。"),
    ),
    "lang": (
        L("内置菜单与日志语言", "內建選單與日誌語言", "Port Menu Language", "ポートメニュー言語"),
        L("通过 --lang 指定端口内置菜单（F10/F11）与引擎提示的显示语言。", "透過 --lang 指定連接埠內建選單（F10/F11）與引擎提示的顯示語言。", "Sets the display language of the port's built-in menu via --lang.", "--lang でポート内蔵メニューやエンジン通知の表示言語を指定します。"),
    ),
    "draw_distance": (
        L("绘制距离倍率", "繪製距離倍率", "Draw Distance Scale", "描画距離倍率"),
        L("全局缩放建筑物、载具与环境物体的可见绘制距离倍率。", "全域縮放建築物、載具與環境物體的可見繪製距離倍率。", "Globally scales visible draw distance for buildings, vehicles, and world objects.", "建物や車両・オブジェクトの描画距離倍率を調整します。"),
    ),
    "texture_distance_medium_mat": (
        L("纹理距离（中材质）", "紋理距離（中材質）", "Texture Distance (Medium Materials)", "テクスチャ距離（中マテリアル）"),
        L("缩放中等细节材质纹理保持高清晰度的距离倍率。", "縮放中等細節材質紋理保持高清晰度的距離倍率。", "Scales texture streaming detail distance for medium-detail materials.", "中ディテールマテリアルのテクスチャ詳細距離倍率を調整します。"),
    ),
    "texture_distance_lone_hd": (
        L("纹理距离（独立高清）", "紋理距離（獨立高畫質）", "Texture Distance (Standalone HD)", "テクスチャ距離（独立高精細）"),
        L("缩放无父级独立高精度模型的纹理细节加载距离倍率。", "縮放無父級獨立高精度模型的紋理細節載入距離倍率。", "Scales texture streaming detail distance for standalone high-detail models.", "親モデルを持たない独立高精細モデルのテクスチャ詳細距離を調整します。"),
    ),
}


# Reused controls may write to an INI file or to a different engine variable.
# Their descriptions must not name the port that supplied the original template.
SHARED_DESCRIPTIONS: dict[str, dict[str, str]] = {
    "depth_of_field": L("控制镜头景深虚化效果。", "控制鏡頭景深模糊效果。", "Toggle depth-of-field blur.", "被写界深度によるぼかしを切り替えます。"),
    "language": L("选择游戏内菜单和叠加层的显示语言。", "選擇遊戲內選單和重疊介面的顯示語言。", "Choose the display language for in-game menus and overlays.", "ゲーム内メニューとオーバーレイの表示言語を選択します。"),
    "prompts": L("选择游戏内操作提示使用的按键图标。", "選擇遊戲內操作提示使用的按鍵圖示。", "Choose the button icons shown in game.", "ゲーム内の操作ガイドに表示するボタンのアイコンを選択します。"),
    "ds_triggers": L("控制 DualSense 手柄的自适应扳机反馈。", "控制 DualSense 手把的自適應扳機回饋。", "Configure adaptive trigger feedback on DualSense controllers.", "DualSense のアダプティブトリガーの反応を設定します。"),
    "sensitivity": L("调整鼠标控制视角时的灵敏度倍率。", "調整滑鼠控制視角時的靈敏度倍率。", "Adjust the mouse look sensitivity multiplier.", "マウスによる視点操作の感度倍率を調整します。"),
    "invert_y": L("反转鼠标控制视角时的上下方向。", "反轉滑鼠控制視角時的上下方向。", "Invert vertical mouse movement when looking around.", "マウスによる視点操作の上下方向を反転します。"),
    "vehicle_auto_center": L("设置驾驶载具时视角自动回正的方式。", "設定駕駛載具時視角自動回正的方式。", "Choose how the camera recenters while driving.", "運転中にカメラが正面に戻る動作を設定します。"),
    "display_mode": L("选择游戏窗口的显示方式。", "選擇遊戲視窗的顯示方式。", "Choose how the game window is displayed.", "ゲーム画面の表示モードを選択します。"),
    "frame_cap": L("限制最终输出帧率，包含帧生成产生的帧。", "限制最終輸出幀率，包含幀生成產生的影格。", "Limit the displayed frame rate, including generated frames.", "生成フレームを含む表示フレームレートの上限を設定します。"),
    "aim_vignette": L("控制瞄准时画面边缘的暗角效果。", "控制瞄準時畫面邊緣的暗角效果。", "Toggle the vignette at the edges of the screen while aiming.", "照準を合わせたときに画面の周辺を暗くする効果を切り替えます。"),
    "shader_toast": L("在后台编译着色器时显示提示。", "在背景編譯著色器時顯示提示。", "Show a notification while shaders compile in the background.", "バックグラウンドでシェーダーをコンパイルしている間、通知を表示します。"),
    "fg_backend": L("选择 DLSS 帧生成使用的接口。", "選擇 DLSS 幀生成使用的介面。", "Choose the backend for DLSS Frame Generation.", "DLSS フレーム生成に使うバックエンドを選択します。"),
    "mfg_unlocker": L("在支持的 RTX 40 系列显卡上解锁 3×/4× 帧生成。", "在支援的 RTX 40 系列顯示卡上解鎖 3×/4× 幀生成。", "Unlock 3× and 4× frame generation on supported RTX 40 series GPUs.", "対応する RTX 40 シリーズの GPU で 3 倍・4 倍のフレーム生成を有効にします。"),
    "cardBudget": L("通过 --card-budget 设置兼容层可用的显存容量上限（MiB）。", "透過 --card-budget 設定相容層可用的顯示記憶體容量上限（MiB）。", "Set the VRAM budget available to the compatibility layer with --card-budget (MiB).", "--card-budget で互換レイヤーが使用できる VRAM の上限（MiB）を設定します。"),
    "rain_fix": L("控制雨滴渲染修复。", "控制雨滴算繪修正。", "Toggle the rain rendering fix.", "雨の描画を修正する機能を切り替えます。"),
    "vram_limit": L("按显卡可用显存的百分比设置使用上限。", "依顯示卡可用顯示記憶體的百分比設定使用上限。", "Limit VRAM use to a percentage of the available budget.", "使用可能な VRAM に対する使用上限を割合で指定します。"),
    "controls": L("设置游戏使用的输入设备。", "設定遊戲使用的輸入裝置。", "Choose which input devices the game uses.", "ゲームで使用する入力機器を選択します。"),
    "mixed_input": L("允许同时使用键鼠和手柄。", "允許同時使用鍵鼠和手把。", "Allow keyboard and mouse input alongside gamepad input.", "キーボード・マウスとコントローラーを同時に使用できるようにします。"),
    "panel_corner": L("选择性能面板停靠的屏幕角落。", "選擇效能面板停靠的螢幕角落。", "Choose which corner of the screen shows the performance overlay.", "パフォーマンス表示を配置する画面の隅を選択します。"),
    "perf_overlay_style": L("选择性能面板的显示样式。", "選擇效能面板的顯示樣式。", "Choose the appearance of the performance overlay.", "パフォーマンス表示のスタイルを選択します。"),
    "weather_fix": L("控制天气效果渲染修复。", "控制天氣效果算繪修正。", "Toggle the weather rendering fix.", "天候の描画を修正する機能を切り替えます。"),
    "fullscreen": L("以全屏模式显示游戏窗口。", "以全螢幕模式顯示遊戲視窗。", "Display the game in full screen.", "ゲームをフルスクリーンで表示します。"),
}


# Older templates sometimes append the English help text to a Japanese title.
JAPANESE_DESCRIPTIONS: dict[str, str] = {
    "ray_reconstruction": "DLSS でレイトレーシングの反射と影のノイズを除去します。nvngx_dlssd.dll が必要です。空間フィルターは起動時に設定されます。",
    "crowd_density": "歩行者や街中のイベントの出現密度を 0～150% の範囲で調整します。下げると CPU の処理負荷と描画負荷を抑えられます。",
    "traffic_density": "走行中の車両と駐車車両の出現密度を 0～150% の範囲で調整します。下げるとシミュレーションと描画の負荷を抑えられます。",
    "gamma": "画面のガンマ値を調整します。既定の設定値 15 はガンマ 2.4 に相当します。",
    "motion_blur_limit": "モーションブラーの長さの上限を設定します。既定値は 16 です。",
    "motion_blur_scale": "モーションブラーの長さに掛ける倍率を設定します。既定値は 1 です。",
    "scaling_mode": "出力解像度に対する内部描画解像度の比率を設定します。DLSS または FSR で拡大する場合は、その設定が優先されます。",
    "alpha_transmission": "葉や布などの薄い面を透過する光の描画品質を設定します。",
    "directional_screen_space_shadow_quality": "太陽光によるスクリーンスペースシャドウの品質を設定します。",
    "mirror_quality": "鏡に映り込む景色の描画品質を設定します。",
    "rt_lod_light_shadows": "遠くの光源による影をレイトレーシングで描画するかどうかを設定します。",
    "shadow_alpha_shadow_quality": "半透明の物体が落とす影の描画品質を設定します。",
    "shadow_alpha_tinted_shadows": "半透明の物体の色を影に反映するかどうかを設定します。",
    "shadow_grass_shadows": "草が落とす影の描画品質を設定します。",
    "shadow_long_shadows": "長く伸びる影の描画を設定します。",
    "shadow_particle_shadows": "パーティクルが落とす影の描画を設定します。",
    "ssro_sample_count": "スクリーンスペースの反射と遮蔽の計算に使うサンプル数を設定します。",
    "subsurface_scatter_quality": "肌などの表面下で光が散乱する表現の品質を設定します。",
    "timecycle_quality": "時刻に応じて変化する空や光の描画品質を設定します。",
    "volumetrics_lighting_quality": "霧や煙などのボリューム表現に対する照明の品質を設定します。",
    "water_reflection_res_x": "水面に映り込む景色の横方向の解像度を設定します。",
    "water_reflection_res_y": "水面に映り込む景色の縦方向の解像度を設定します。",
    "world_height_shadow_quality": "地形の高さマップから生成する影の品質を設定します。",
    "damage_models_enabled": "車両やオブジェクトに損傷モデルを使用するかどうかを設定します。",
    "deepsurface_quality": "雪、泥、砂などの変形する地面の描画品質を設定します。",
    "fur_display_quality": "動物の毛並みの描画品質を設定します。",
    "hair_gpu_memory_budget": "髪の描画に割り当てるビデオメモリの上限を設定します。",
    "imposter_quality": "遠景の立体物を代替する平面画像の品質を設定します。",
    "pom_quality": "視差遮蔽マッピングによる凹凸表現の品質を設定します。",
    "tessellation": "ポリゴンを細分化する度合いを設定します。",
    "tree_tessellation_enabled": "樹木の描画にテッセレーションを使用するかどうかを設定します。",
    "volumetrics_raymarch_resolution_unclamped": "ボリューム描画のレイマーチングで解像度の上限を解除します。",
    "water_simulation_quality": "水の動きのシミュレーション品質を設定します。",
    "water_surface_wave_sim_quality": "水面の波のシミュレーション品質を設定します。",
    "water_tessellation_quality": "水面を構成するポリゴンの細分化の度合いを設定します。",
    "decoration_resolution_shift": "装飾用テクスチャの解像度を 2 の累乗で下げる段階数を設定します。",
    "lens_flares_screen_res_div_exponent": "画面解像度を 2 の累乗で割り、レンズフレアの描画解像度を決めます。",
    "manual_mip_bias": "テクスチャの詳細度を補正します。負の値ほど鮮明に、正の値ほどぼやけて表示されます。",
    "map_msaa": "マップの輪郭を滑らかにするマルチサンプリングを設定します。",
    "max_tex_upgrades_per_frame": "1 フレームで高精細な画像に切り替えられるテクスチャの最大数を設定します。",
    "ped_max_texture_quality": "人物に使用するテクスチャの品質の上限を設定します。",
    "ped_prop_max_texture_quality": "人物の装飾品に使用するテクスチャの品質の上限を設定します。",
    "small_cull_threshold": "小さなオブジェクトを描画対象から除外するサイズのしきい値を設定します。",
    "tex_lod_scale_buildings": "建物の高精細テクスチャを表示する距離の倍率を設定します。",
    "tex_lod_scale_global": "すべての高精細テクスチャを表示する距離の倍率を設定します。",
    "tex_lod_scale_hd": "高精細モデルのテクスチャの詳細を維持する距離の倍率を設定します。",
    "tex_lod_scale_lod": "遠景モデルのテクスチャの詳細を維持する距離の倍率を設定します。",
    "tex_lod_scale_mat_high": "高詳細マテリアルのテクスチャの詳細を維持する距離の倍率を設定します。",
    "tex_lod_scale_mat_low": "低詳細マテリアルのテクスチャの詳細を維持する距離の倍率を設定します。",
    "tex_lod_scale_mat_med": "中詳細マテリアルのテクスチャの詳細を維持する距離の倍率を設定します。",
    "tex_lod_scale_objects": "オブジェクトの高精細テクスチャを表示する距離の倍率を設定します。",
    "tex_lod_scale_orphan_hd": "親を持たない高精細モデルのテクスチャの詳細を維持する距離の倍率を設定します。",
    "tex_lod_scale_slod1": "遠景のレベル 1 モデルでテクスチャの詳細を維持する距離の倍率を設定します。",
    "tex_lod_scale_slod2": "遠景のレベル 2 モデルでテクスチャの詳細を維持する距離の倍率を設定します。",
    "tex_lod_scale_slod3": "遠景のレベル 3 モデルでテクスチャの詳細を維持する距離の倍率を設定します。",
    "tex_lod_scale_slod4": "遠景のレベル 4 モデルでテクスチャの詳細を維持する距離の倍率を設定します。",
    "transfer_queues_enabled": "ゲームがデータ転送用のキューを使用できるようにします。",
    "vehicle_hd_count": "同時に高精細で描画する車両の台数を設定します。",
    "vehicle_lod_bias": "車両モデルの詳細度を切り替える基準を補正します。",
    "vehicle_max_texture_quality": "車両に使用するテクスチャの品質の上限を設定します。",
    "weapon_max_texture_quality": "武器に使用するテクスチャの品質の上限を設定します。",
    "vsync": "画面の更新に合わせてフレームを表示し、映像のずれを防ぎます。ドライバーが対応していれば DLSS フレーム生成と併用できます。",
    "dark_edges": "試験的な機能です。オフにすると画面の上下左右を暗くする処理を省きます。四角いノイズが出る場合はオンに戻してください。",
    "film_grain": "オフにすると映像に重ねる粒状ノイズを除去します。ゲームバージョン 1.0.2.1 専用の試験的な機能で、実際のゲーム内では未確認です。",
    "heat_haze": "試験的な機能です。オフにすると空や大気の描画を保ったまま、熱による揺らぎを省きます。",
    "lens_flare": "太陽や強い光源によるレンズフレアを設定します。ゲームバージョン 1.0.2.1 向けです。",
    "vignette": "試験的な機能です。オフにすると画面の四隅を暗くする処理を省きますが、最終描画がわずかに遅くなります。",
    "hdr": "HDR10（BT.2020 PQ）で出力します。対象のディスプレイで Windows の HDR が無効な場合は SDR 出力に切り替わります。",
    "lens_flares": "オフにすると太陽や強い光源によるレンズフレアを除去します。ゲームバージョン 1.0.2.1 専用の試験的な機能で、実際のゲーム内では未確認です。",
    "desired_fps": "上限とは別に記録される目標フレームレートです。ゲーム側がこの値を参照するかは未確認です。",
    "graphics_quality_preset": "ゲームの画質プリセット番号です。ゲーム側がこの値を参照するかは未確認です。",
    "sharpen_intensity": "詳細設定用の追加のシャープネス強度です。ゲーム側がこの値を参照するかは未確認です。",
    "texture_quality": "テクスチャ品質の設定です。ゲーム側がこの値を参照するかは未確認です。",
}
