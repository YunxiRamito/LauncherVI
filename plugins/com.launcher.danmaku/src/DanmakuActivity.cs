using System.Globalization;

namespace LauncherV.Danmaku;

/// <summary>
/// 「哦鲸鲸」思考状态的公开文案、计时与瞬时速度档位引擎，严格对齐
/// <c>ccch1mneyyy/dsh-go</c>（<c>app/lib/state/run_pulse.dart</c>、<c>app/lib/ui/chat/activity_copy.dart</c>、
/// <c>app/lib/l10n/parts/activity_{zh,en}.arb</c>）以及站点同步 SSE 协议：
/// <list type="bullet">
/// <item>瞬时思考/输出速度：<c>SpeedGauge</c>（进入 3 档 ≥30 tok/s、4 档 ≥75 tok/s，退出滞回 0.8× 即 &lt;24 / &lt;60，
///       每档至少停留 900ms），兼容服务端已算好的 <c>level</c> 及旧版 <c>cps</c>（&gt;0 / ≥8 / ≥24）；</item>
/// <item>鲸尾目标倍率：<see cref="TargetTailRate"/> 将档位与瞬时 <c>tps</c> 平滑映射到 0.30×–2.80×；</item>
/// <item>一句话文案：完整沿用 <c>dsh-go</c> 现有文案池（thinking 40 / 30s 9 / 1m 10 / 5m 10 / waiting 16 /
///       writing 14 / night 11 / weekend 9 / 11 个公历节日 / 春节七天 2025–2035 / rare 12 / retry 3 /
///       rate-limit 3 / compaction 5 / 长轮次提醒 10m·30m·整小时），四语同步（简 / 繁 / 英 / 日），
///       不包含仅适用于 DSH Go 客户端的功能技巧池；相邻 4 秒窗口永不重复。</item>
/// </list>
/// </summary>
internal static class DanmakuActivity
{
    /// <summary>一句文案停留多久（<c>dsh-go</c> <c>phraseWindow = 4s</c>）。</summary>
    internal const long SlotMs = 4000;

    /// <summary>长轮次提醒停留多久（<c>dsh-go</c> <c>reminderWindow = 8s</c>）。</summary>
    internal const long ReminderWindowMs = 8000;

    /// <summary>稀有彩蛋触发概率分母（<c>dsh-go</c> <c>rareOdds = 150</c>）。</summary>
    internal const uint RareOdds = 150;

    /// <summary><c>dsh-go</c> <c>SpeedGauge</c> 3 档进入阈值（tokens/秒）。</summary>
    internal const double EnterLevel3Tps = 30.0;

    /// <summary><c>dsh-go</c> <c>SpeedGauge</c> 4 档进入阈值（tokens/秒）。</summary>
    internal const double EnterLevel4Tps = 75.0;

    /// <summary><c>dsh-go</c> <c>SpeedGauge</c> 退出滞回比例（0.8× → 24 / 60 tok/s）。</summary>
    internal const double SpeedExitRatio = 0.8;

    /// <summary><c>dsh-go</c> <c>SpeedGauge</c> 单档最短停留时长（毫秒）。</summary>
    internal const long SpeedMinDwellMs = 900;

    private const long MinuteMs = 60_000;
    private const long HourMs = 60 * MinuteMs;

    /// <summary>参与轮播的阶段。</summary>
    private static readonly HashSet<string> RotatingPhases = ["waiting", "thinking", "writing", "retry", "compaction"];

    /// <summary>有瞬时速度流的阶段（思考 / 输出）。</summary>
    private static readonly HashSet<string> FlowPhases = ["thinking", "writing"];

    private static readonly HashSet<string> StillPhases = ["approval", "question", "stopping"];

    // 每行：简体中文、繁體中文、English、日本語。
    private static readonly string[][] Labels =
    [
        ["空闲", "空閒", "Idle", "待機"],
        ["等待回复", "等待回覆", "Waiting", "応答待ち"],
        ["思考中", "思考中", "Thinking", "思考中"],
        ["输出中", "輸出中", "Writing", "出力中"],
        ["等待重试", "等待重試", "Retrying", "再試行待ち"],
        ["压缩上下文", "壓縮上下文", "Compacting", "文脈を圧縮中"],
        ["调用工具中", "調用工具中", "Calling a tool", "ツール呼び出し中"],
        ["查看技能", "查看技能", "Checking skills", "スキルを確認中"],
        ["等待确认", "等待確認", "Awaiting approval", "承認待ち"],
        ["等待回答", "等待回答", "Awaiting answer", "回答待ち"],
        ["正在停止", "正在停止", "Stopping", "停止中"],
    ];

    private const int LabelIdle = 0;
    private const int LabelWaiting = 1;
    private const int LabelThinking = 2;
    private const int LabelWriting = 3;
    private const int LabelRetry = 4;
    private const int LabelCompaction = 5;
    private const int LabelTool = 6;
    private const int LabelSkill = 7;
    private const int LabelApproval = 8;
    private const int LabelQuestion = 9;
    private const int LabelStopping = 10;

    // 站点访客安全固定句：不暴露工具身份与命令细节。
    private static readonly string[][] FxTool =
    [
        ["让我看看“工具”", "讓我看看「工具」", "Let me check the “tool”", "「ツール」を見てみます"],
    ];

    private static readonly string[][] FxSkill =
    [
        ["每天都会提升自己", "每天都會提升自己", "I get a little better every day", "毎日少しずつ成長します"],
    ];

    // 以下全部文案池取自 ccch1mneyyy/dsh-go (main) app/lib/ui/chat/activity_copy.dart + activity_{zh,en}.arb。

    private static readonly string[][] PoolWaiting =
    [
        ["呼叫模型…", "呼叫模型…", "Calling the model…", "モデルを呼び出し中…"],
        ["模型在路上了", "模型在路上了", "Model’s on its way", "モデルが向かってるよ"],
        ["等它开口…", "等它開口…", "Waiting for a word…", "話し出すのを待ってるよ…"],
        ["它在组织语言", "它在組織語言", "Finding the right words", "言葉を整えてるところ"],
        ["叫醒模型中…", "叫醒模型中…", "Waking the model up…", "モデルを起こしてるよ…"],
        ["等它伸懒腰", "等它伸懶腰", "Letting it stretch", "背伸びが終わるのを待機中"],
        ["它打了个哈欠", "它打了個哈欠", "The model just yawned", "モデルがふわっとあくびした"],
        ["模型：来了来了", "模型：來了來了", "Model: on my way", "モデル「今行くよ〜」"],
        ["等它出字", "等它出字", "Waiting for the first words", "最初の文字を待ってるよ"],
        ["还在排队", "還在排隊", "Still in the queue", "まだ順番待ち中"],
        ["它在酝酿", "它在醞釀", "Something’s brewing", "いい答えを温めてるところ"],
        ["模型在喝水", "模型在喝水", "Model’s taking a sip", "モデルがひと口お水を飲み中"],
        ["等它热身", "等它熱身", "Letting it warm up", "ウォーミングアップ中"],
        ["模型在冥想", "模型在冥想", "Model’s meditating", "モデルが瞑想中"],
        ["等它眨个眼", "等它眨個眼", "Waiting for it to blink", "まばたき一回分だけ待ってね"],
        ["它说稍等", "它說稍等", "It says, “one moment”", "ちょっと待ってってさ"],
    ];

    private static readonly string[][] PoolThinking =
    [
        ["嗯…让我捋捋", "嗯…讓我捋捋", "Hmm… let me untangle this", "うーん…ちょっと整理させて"],
        ["盘一下盘一下", "盤一下盤一下", "Let’s work through this", "よし、じっくり考えてみよう"],
        ["大脑转起来了", "大腦轉起來了", "Brain gears turning", "頭がフル回転してきた"],
        ["给我一秒", "給我一秒", "Give me a second", "ちょっと一秒だけ"],
        ["脑子在冒烟", "腦子在冒煙", "Brain’s working overtime", "頭から煙が出そう"],
        ["想呢想呢", "想呢想呢", "Thinking, thinking", "考えてるよ考えてるよ"],
        ["别催别催", "別催別催", "One thought at a time", "せかさないでね"],
        ["让我琢磨下", "讓我琢磨下", "Let me ponder that", "ちょっと考えさせて"],
        ["理一理逻辑", "理一理邏輯", "Sorting out the logic", "ロジックを整理中"],
        ["小脑瓜动一下", "小腦瓜動一下", "Putting my brain to work", "小さな頭を動かしてみよう"],
        ["让我理理", "讓我理理", "Let me sort this out", "ちょっと頭を整理するね"],
        ["翻翻脑子", "翻翻腦子", "Searching my memory", "記憶の引き出しを探り中"],
        ["脑内风暴中", "腦內風暴中", "Brainstorming", "脳内ブレスト中"],
        ["嗯…让我品品", "嗯…讓我品品", "Hmm… let that sink in", "うーん…じっくり味わってみる"],
        ["稍等，在想", "稍等，在想", "One moment, thinking", "ちょっと待って、考え中"],
        ["挠头…", "撓頭…", "Scratching my head…", "頭をかきかき…"],
        ["让子弹飞一会儿", "讓子彈飛一會兒", "Let’s see how this lands", "もうちょっと様子を見よう"],
        ["思路加载中", "思路載入中", "Thoughts loading", "アイデア読み込み中"],
        ["琢磨中", "琢磨中", "Mulling it over", "あれこれ考え中"],
        ["嗯…让我拆一下", "嗯…讓我拆一下", "Hmm… let me break it down", "うーん…分解してみよう"],
        ["脑内跑火车", "腦內跑火車", "All aboard the thought train", "思考列車が出発進行"],
        ["嗯…有点东西", "嗯…有點東西", "Hmm… there’s something here", "うーん…何か掴めそう"],
        ["小跑一下思路", "小跑一下思路", "Taking this idea for a jog", "思考を軽くジョギング中"],
        ["等下，有画面了", "等下，有畫面了", "Wait, I can picture it", "待って、イメージが見えてきた"],
        ["思考泡泡", "思考泡泡", "Thought bubbles", "思考のあわあわ"],
        ["脑电波传输中", "腦電波傳輸中", "Brainwaves incoming", "脳波を送信中"],
        ["脑子在煮咖啡", "腦子在煮咖啡", "Brain’s brewing coffee", "頭の中でコーヒーを淹れ中"],
        ["我打个腹稿", "我打個腹稿", "Drafting it in my head", "頭の中で下書き中"],
        ["嗯，来了来了", "嗯，來了來了", "Ah, it’s coming to me", "おっ、きたきた"],
        ["脑子冒泡泡", "腦子冒泡泡", "Ideas bubbling up", "アイデアがぽこぽこ浮かんできた"],
        ["冲了，拿下它", "衝了，拿下它", "Rolling up my sleeves", "よし、片づけるぞ"],
        ["闪个思路", "閃個思路", "A spark of an idea", "ひらめきがキラリ"],
        ["先捋一下逻辑", "先捋一下邏輯", "Let’s sort the logic first", "まずは筋道を整理しよう"],
        ["定位一下", "定位一下", "Pinpointing it", "ポイントを特定中"],
        ["排查一下", "排查一下", "Looking into it", "ちょっと調べてみるね"],
        ["loading 99%", "loading 99%", "loading 99%", "loading 99%"],
        ["思考.gif", "思考.gif", "thinking.gif", "思考.gif"],
        ["让我康康", "讓我康康", "Lemme take a look", "ちょっと見せてね"],
        ["嗯…有点意思", "嗯…有點意思", "Hmm… interesting", "うーん…なかなか面白い"],
        ["搓搓手想想", "搓搓手想想", "Warming up my brain", "手をこすって考え中"],
    ];

    private static readonly string[][] PoolNight =
    [
        ["修仙中…", "修仙中…", "Transcending bedtime…", "夜更かし修行中…"],
        ["深夜冒泡", "深夜冒泡", "A little late-night hello", "深夜にひょっこり"],
        ["你也是夜猫子呀", "你也是夜貓子呀", "You’re a night owl too?", "きみも夜型なんだね"],
        ["月亮不睡我不睡", "月亮不睡我不睡", "If the moon’s up, I’m up", "お月様が起きてるうちは起きてるよ"],
        ["夜里脑子慢，谅解", "夜裡腦子慢，諒解", "Late-night brain, go easy", "深夜モードで頭がゆっくりめ、許してね"],
        ["熬夜冠军上线", "熬夜冠軍上線", "Night owl champion online", "夜更かしチャンピオン参上"],
        ["困了，但能行", "困了，但能行", "Sleepy, but I’ve got this", "眠いけど、まだいける"],
        ["过了零点照样肝", "過了零點照樣肝", "Still going past midnight", "0時を過ぎてもまだまだ現役"],
        ["深夜档营业", "深夜檔營業", "Open for the night shift", "深夜シフト営業中"],
        ["星星都睡了", "星星都睡了", "Even the stars are asleep", "お星様ももう寝ちゃったよ"],
        ["凌晨还在死磕", "凌晨還在死磕", "Grinding into the small hours", "明け方まで粘り中"],
    ];

    private static readonly string[][] PoolThinking30s =
    [
        ["嗯，让我细想想", "嗯，讓我細想想", "Let me think this through", "うーん、よく考えてみよう"],
        ["30 秒了，稳住别慌", "30 秒了，穩住別慌", "30 seconds in, staying cool", "30秒経過、落ち着いていこう"],
        ["别急，快出结果了", "別急，快出結果了", "Hang tight, nearly there", "焦らず待ってね、もう少し"],
        ["让我再捋一捋", "讓我再捋一捋", "Let me take another pass", "もう一度整理してみるね"],
        ["稳住，思路在线", "穩住，思路在線", "Locked in, still on track", "大丈夫、思考は途切れてないよ"],
        ["有眉目了", "有眉目了", "Getting somewhere", "だんだん見えてきた"],
        ["转圈圈…", "轉圈圈…", "Going in circles…", "ぐるぐる考え中…"],
        ["马上马上", "馬上馬上", "Any moment now", "もうすぐもうすぐ"],
        ["还在定位", "還在定位", "Still narrowing it down", "まだ絞り込み中"],
    ];

    private static readonly string[][] PoolThinking1m =
    [
        ["1 分钟，还在想", "1 分鐘，還在想", "One minute, still thinking", "1分経過、まだ考え中"],
        ["这题有点东西", "這題有點東西", "Now that’s a challenge", "この問い、なかなか手ごわい"],
        ["让我再钻研下", "讓我再鑽研下", "Let me dig a little deeper", "もう少し掘り下げさせて"],
        ["问题不简单", "問題不簡單", "There’s more to this", "一筋縄ではいかないね"],
        ["越挖越深了", "越挖越深了", "Going down the rabbit hole", "どんどん深掘りしてる"],
        ["脑细胞在燃烧", "腦細胞在燃燒", "Brain cells firing away", "脳細胞が燃えてる"],
        ["快拨云见日了", "快撥雲見日了", "Almost cracked it", "そろそろ霧が晴れそう"],
        ["这个有点绕…", "這個有點繞…", "This one’s a little twisty…", "ちょっとややこしいな…"],
        ["烧脑中…", "燒腦中…", "Giving my brain a workout…", "フル回転で考え中…"],
        ["别走，快了", "別走，快了", "Stay with me, almost there", "離れないでね、もうすぐ"],
    ];

    private static readonly string[][] PoolThinking5m =
    [
        ["5 分钟，大工程", "5 分鐘，大工程", "Five minutes. Quite a project", "5分経過、なかなかの大仕事"],
        ["这把我得认真", "這把我得認真", "Time to get serious", "ここは本気を出さないと"],
        ["确实有点绕", "確實有點繞", "This is a bit tricky", "たしかにちょっと複雑だ"],
        ["我在修仙", "我在修仙", "Reaching a higher plane", "悟りの境地に入りそう"],
        ["快好了，真的", "快好了，真的", "Almost there, promise", "もうすぐできる、ほんとに"],
        ["绕了地球一圈", "繞了地球一圈", "Took the scenic route", "思考が地球を一周してきた"],
        ["在收尾了", "在收尾了", "Wrapping things up", "仕上げに入ってるよ"],
        ["给我一首歌的时间", "給我一首歌的時間", "Give me one song’s worth", "もう一曲分だけ時間をちょうだい"],
        ["憋大招中", "憋大招中", "Preparing the big move", "大技を溜め中"],
        ["这个需求很简单（不是）", "這個需求很簡單（不是）", "Easy request. Or is it?", "簡単な依頼だよ（嘘）"],
    ];

    private static readonly string[][] PoolWriting =
    [
        ["组织语言中", "組織語言中", "Finding the words", "言葉をまとめ中"],
        ["码字中", "碼字中", "Typing away", "カタカタ入力中"],
        ["下笔如有神", "下筆如有神", "Words flowing like magic", "筆がスラスラ進むよ"],
        ["在写了在写了", "在寫了在寫了", "Writing, writing", "書いてるよ書いてるよ"],
        ["字斟句酌", "字斟句酌", "Choosing each word", "一語一語ていねいに選んでる"],
        ["一气呵成", "一氣呵成", "All in one flow", "一気に書き上げ中"],
        ["整理成人话", "整理成人話", "Putting it in plain words", "わかりやすく言い換え中"],
        ["把想法写下来", "把想法寫下來", "Putting ideas into words", "考えを文章にしてるよ"],
        ["敲字中", "敲字中", "Tapping away", "トントン打ち込み中"],
        ["马上写完", "馬上寫完", "Almost done writing", "もう少しで書き終わるよ"],
        ["娓娓道来", "娓娓道來", "Let me tell you", "じっくり説明してるよ"],
        ["奋笔疾书", "奮筆疾書", "Writing up a storm", "猛スピードで執筆中"],
        ["笔下生风", "筆下生風", "Words flying onto the page", "スイスイ書き進め中"],
        ["排个版", "排個版", "Tidying up the layout", "読みやすく整え中"],
    ];

    private static readonly string[][] PoolRetry =
    [
        ["稍等，重试中", "稍等，重試中", "Hang tight, retrying", "ちょっと待って、再試行中"],
        ["刚被拒了，退避一下", "剛被拒了，退避一下", "Turned away. Backing off", "弾かれたので少し待ってから再挑戦"],
        ["再敲一次门", "再敲一次門", "Knocking once more", "もう一回ノックしてみるよ"],
    ];

    private static readonly string[][] PoolRateLimit =
    [
        ["被限流了，缓缓再试", "被限流了，緩緩再試", "Rate limited. Taking a break", "レート制限中、ひと息おいて再試行"],
        ["429 了，歇口气再来", "429 了，歇口氣再來", "429. A breather, then retry", "429だよ、少し休んでから再挑戦"],
        ["排队的人有点多", "排隊的人有點多", "Quite a queue today", "ただいま行列が長めです"],
    ];

    private static readonly string[][] PoolCompaction =
    [
        ["收拾一下上下文…", "收拾一下上下文…", "Tidying up the context…", "コンテキストを片づけ中…"],
        ["整理背包中…", "整理背包中…", "Organizing my backpack…", "リュックの中を整理中…"],
        ["腾地方中", "騰地方中", "Making some room", "スペースを空けてるよ"],
        ["给记忆瘦个身", "給記憶瘦個身", "Trimming my memory", "記憶をスリム化中"],
        ["打包旧对话", "打包舊對話", "Packing up old chats", "前の会話をまとめ中"],
    ];

    private static readonly string[][] PoolWeekend =
    [
        ["周末摸鱼中", "週末摸魚中", "A little weekend chill", "週末まったり中"],
        ["周末也在！", "週末也在！", "Here on weekends too!", "週末もちゃんといるよ！"],
        ["放假也陪你", "放假也陪你", "Here on days off too", "お休みの日も一緒だよ"],
        ["周末不关机", "週末不關機", "No weekend shutdown", "週末も休まず稼働中"],
        ["周末偷着卷", "週末偷著卷", "Sneaky weekend grind", "週末にこっそり頑張り中"],
        ["周末也在卷？", "週末也在卷？", "Working on the weekend too?", "週末も頑張ってるの？"],
        ["周末模式 ON", "週末模式 ON", "Weekend mode ON", "週末モード ON"],
        ["周末在修 bug", "週末在修 bug", "Weekend bug fixing", "週末バグ退治中"],
        ["周末限定皮肤", "週末限定皮膚", "Weekend-exclusive look", "週末限定スキンだよ"],
    ];

    private static readonly string[][] PoolRare =
    [
        ["SSR！稀有彩蛋", "SSR！稀有彩蛋", "SSR! Rare Easter egg", "SSR！レア隠しメッセージ"],
        ["UR 掉落", "UR 掉落", "UR drop", "UR ドロップ！"],
        ["金色传说！", "金色傳說！", "Legendary drop!", "レジェンダリー演出！"],
        ["出金了！", "出金了！", "Gold drop!", "金枠きたー！"],
        ["彩蛋砸脸", "彩蛋砸臉", "An Easter egg found you", "隠しネタが降ってきた"],
        ["天选时刻", "天選時刻", "The chosen moment", "選ばれし瞬間"],
        ["你发现了隐藏款", "你發現了隱藏款", "You found the hidden edition", "シークレット枠を発見！"],
        ["触发隐藏对话", "觸發隱藏對話", "Secret chat unlocked", "隠しセリフ解放"],
        ["稀有度 MAX", "稀有度 MAX", "Rarity MAX", "レア度 MAX"],
        ["欧皇降临", "歐皇降臨", "Luck is on your side", "豪運降臨！"],
        ["暴击了", "暴擊了", "Critical hit", "クリティカルヒット！"],
        ["这波在大气层", "這波在大氣層", "Next-level thinking", "発想が大気圏レベル"],
    ];

    /// <summary>公历固定节日彩蛋（<c>dsh-go</c> <c>holidayPhrases</c> 全 11 个日期、每日期多句池）。</summary>
    private static readonly Dictionary<string, string[][]> Holidays = new(StringComparer.Ordinal)
    {
        ["01-01"] =
        [
            ["新年快乐！", "新年快樂！", "Happy New Year!", "あけましておめでとう！"],
            ["元旦快乐", "元旦快樂", "Happy New Year", "ハッピーニューイヤー"],
            ["新的一年，新的 bug", "新的一年，新的 bug", "New year, new bugs", "新しい年、新しいバグ"],
            ["新年第一行代码", "新年第一行程式碼", "First line of code this year", "今年最初の一行コード"],
            ["开工大吉", "開工大吉", "Here’s to a great start", "今年もいいスタートを切ろう"],
        ],
        ["02-14"] =
        [
            ["情人节也在敲代码", "情人節也在敲程式碼", "Coding on Valentine’s Day too", "バレンタインもコード書き中"],
            ["代码才是真爱", "程式碼才是真愛", "Code is true love", "コードこそ真実の愛"],
            ["今天不约会？", "今天不約會？", "No date today?", "今日はデートじゃないの？"],
            ["键盘就是玫瑰", "鍵盤就是玫瑰", "Keyboards are my roses", "キーボードが薔薇のかわり"],
        ],
        ["03-14"] =
        [
            ["π 节快乐", "π 節快樂", "Happy π Day", "円周率の日おめでとう"],
            ["3.1415926…", "3.1415926…", "3.1415926…", "3.1415926…"],
            ["今天的圆格外圆", "今天的圓格外圓", "Extra-round circles today", "今日の円はひときわ丸い"],
        ],
        ["04-01"] =
        [
            ["愚人节快乐", "愚人節快樂", "Happy April Fools’ Day", "エイプリルフールだよ"],
            ["这个 bug 是假的吧", "這個 bug 是假的吧", "This bug’s a prank, right?", "このバグ、ドッキリだよね？"],
            ["小心假报错", "小心假報錯", "Watch out for prank errors", "偽エラーに気をつけて"],
            ["骗你的，没报错", "騙你的，沒報錯", "Just kidding, no errors", "うそだよ、エラーなし！"],
        ],
        ["05-01"] =
        [
            ["劳动节还在卷", "勞動節還在卷", "Still working on Labor Day", "メーデーも頑張り中"],
            ["劳动最光荣", "勞動最光榮", "A little pride in the work", "働くって誇らしいね"],
            ["打工人打工魂", "打工人打工魂", "Worker mode: all in", "仕事魂、全開！"],
        ],
        ["06-01"] =
        [
            ["儿童节快乐", "兒童節快樂", "Happy Children’s Day", "子どもの日おめでとう"],
            ["谁还不是个宝宝", "誰還不是個寶寶", "We’re all kids at heart", "心はいつだって子どもだよ"],
            ["今天代码要写得可爱", "今天程式碼要寫得可愛", "Cute code only today", "今日はかわいく書こう"],
        ],
        ["10-24"] =
        [
            ["1024 程序员节快乐", "1024 程式設計師節快樂", "Happy 1024 Programmers’ Day", "1024 プログラマーの日おめでとう"],
            ["今天是程序员节", "今天是程式設計師節", "It’s Programmers’ Day", "今日はプログラマーの日"],
            ["1024，节日快乐", "1024，節日快樂", "1024, happy coding day", "1024、ハッピーコーディング！"],
            ["程序员节也在写代码", "程式設計師節也在寫程式碼", "Coding on our holiday too", "記念日もやっぱりコード書き"],
        ],
        ["10-31"] =
        [
            ["万圣节快乐", "萬聖節快樂", "Happy Halloween", "ハッピーハロウィーン"],
            ["不给糖就捣蛋", "不給糖就搗蛋", "Trick or treat", "トリック・オア・トリート"],
            ["代码也会吓人", "程式碼也會嚇人", "Code can be spooky too", "コードもたまにはホラーだよ"],
        ],
        ["12-24"] =
        [
            ["平安夜快乐", "平安夜快樂", "Happy Christmas Eve", "ハッピークリスマスイブ"],
            ["平安夜还在肝", "平安夜還在肝", "Shipping on Christmas Eve", "イブの夜も稼働中"],
            ["今晚写代码有礼物", "今晚寫程式碼有禮物", "Code tonight, gifts await", "今夜頑張ればプレゼントがあるかも"],
        ],
        ["12-25"] =
        [
            ["圣诞快乐", "聖誕快樂", "Merry Christmas", "メリークリスマス"],
            ["圣诞也陪你", "聖誕也陪你", "Here with you for Christmas", "クリスマスも一緒だよ"],
            ["圣诞限定彩蛋", "聖誕限定彩蛋", "A Christmas-only Easter egg", "クリスマス限定イースターエッグ"],
            ["麋鹿送代码来了", "麋鹿送程式碼來了", "Reindeer delivering code", "トナカイがコードを運んできたよ"],
        ],
        ["12-31"] =
        [
            ["跨年夜", "跨年夜", "New Year’s Eve", "大晦日だよ"],
            ["今年最后一把", "今年最後一把", "One last run this year", "今年ラストの一勝負"],
            ["准备跨年", "準備跨年", "Ready for the new year", "年越しの準備はいい？"],
            ["明年见！", "明年見！", "See you next year!", "また来年ね！"],
        ],
    };

    /// <summary>春节初一日期表（<c>dsh-go</c> <c>lunarNewYearDays</c> 2025–2035，覆盖初一至初七）。</summary>
    private static readonly (int Year, int Month, int Day)[] LunarNewYearStarts =
    [
        (2025, 1, 29), (2026, 2, 17), (2027, 2, 6), (2028, 1, 26), (2029, 2, 13),
        (2030, 2, 3), (2031, 1, 23), (2032, 2, 11), (2033, 1, 31), (2034, 2, 19),
        (2035, 2, 8),
    ];

    private static readonly string[][] Zodiacs =
    [
        ["鼠", "鼠", "Rat", "子"],
        ["牛", "牛", "Ox", "丑"],
        ["虎", "虎", "Tiger", "寅"],
        ["兔", "兔", "Rabbit", "卯"],
        ["龙", "龍", "Dragon", "辰"],
        ["蛇", "蛇", "Snake", "巳"],
        ["马", "馬", "Horse", "午"],
        ["羊", "羊", "Goat", "未"],
        ["猴", "猴", "Monkey", "申"],
        ["鸡", "雞", "Rooster", "酉"],
        ["狗", "狗", "Dog", "戌"],
        ["猪", "豬", "Pig", "亥"],
    ];

    private static readonly string[][] PoolLunarNewYearBase =
    [
        ["春节快乐！", "春節快樂！", "Happy Lunar New Year!", "春節おめでとう！"],
        ["过年还在写代码", "過年還在寫程式碼", "Still coding over New Year", "お正月もコード書き中"],
        ["红包拿来", "紅包拿來", "Red envelopes, please", "お年玉ちょうだい〜"],
        ["新春快乐", "新春快樂", "Happy Spring Festival", "あけましておめでとう"],
        ["过年好", "過年好", "New Year greetings", "よいお年を過ごしてね"],
        ["代码也拜个年", "程式碼也拜個年", "The code says Happy New Year", "コードからも新年のご挨拶"],
    ];

    private static readonly string[] LunarZodiacTemplate =
    [
        "{animal}年大吉",
        "{animal}年大吉",
        "Good luck in the Year of the {animal}",
        "{animal}年大吉！",
    ];

    private static readonly string[][] ReminderLong10m =
    [
        ["10 分钟了，这活不小", "10 分鐘了，這活不小", "Ten minutes. Quite a task", "10分経過、なかなかの大仕事だね"],
    ];

    private static readonly string[][] ReminderLong30m =
    [
        ["半小时了，喝口水？", "半小時了，喝口水？", "Half an hour. Water break?", "30分経ったよ、ひと口お水どう？"],
    ];

    private static readonly string[][] ReminderLongHour =
    [
        [
            "已经连续干了 {hours} 小时，歇会儿？",
            "已經連續幹了 {hours} 小時，歇會兒？",
            "{hours} hours straight. Take a break?",
            "{hours}時間ぶっ通しだよ、ちょっと休む？",
        ],
    ];

    private static readonly string[][] NightMerged = [.. PoolThinking, .. PoolNight];

    private static readonly long MinEpochMs =
        new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static readonly long MaxEpochMs =
        new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    /// <summary>把 epoch 毫秒夹进 2000–2100 再转北京时间：服务端时间戳坏掉也不会抛范围异常。</summary>
    private static DateTimeOffset Local8(long milliseconds)
    {
        long clamped = Math.Clamp(milliseconds, MinEpochMs, MaxEpochMs);
        return DateTimeOffset.FromUnixTimeMilliseconds(clamped).ToOffset(TimeSpan.FromHours(8));
    }

    /// <summary>阶段键 → 标题行号。</summary>
    private static int LabelIndex(string phase) => phase switch
    {
        "waiting" => LabelWaiting,
        "thinking" => LabelThinking,
        "writing" => LabelWriting,
        "retry" => LabelRetry,
        "compaction" => LabelCompaction,
        "tool" => LabelTool,
        "skill" => LabelSkill,
        "approval" => LabelApproval,
        "question" => LabelQuestion,
        "stopping" => LabelStopping,
        _ => LabelIdle,
    };

    /// <summary>阶段标题（徽章内用的短名与浮动框第一行都是它）。</summary>
    internal static string PhaseLabel(string? phase, string? language) =>
        At(Labels[LabelIndex(Normalize(phase))], DanmakuLocale.LanguageIndex(language));

    /// <summary>该阶段是不是已知公开阶段。</summary>
    internal static bool IsKnownPhase(string? phase) =>
        phase is "waiting" or "thinking" or "writing" or "retry" or "compaction" or "tool" or "skill"
            or "approval" or "question" or "stopping" or "idle";

    /// <summary>把任意输入归一成一个阶段键。</summary>
    internal static string Normalize(string? phase)
    {
        string key = (phase ?? string.Empty).Trim().ToLowerInvariant();
        return IsKnownPhase(key) ? key : "idle";
    }

    /// <summary>
    /// <c>dsh-go</c> <c>SpeedGauge.targetFor</c> 纯函数（tokens/秒 → 档位 1–4，带 0.8× 滞回）：
    /// <c>tps &lt;= 0</c> → 1；<c>&gt; 0</c> → 2；进入 3 ≥30（退出 &lt;24）；进入 4 ≥75（退出 &lt;60）。
    /// </summary>
    internal static int SpeedGaugeTarget(double tps, int currentLevel)
    {
        if (!double.IsFinite(tps) || tps <= 0)
            return 1;
        int level = Math.Max(currentLevel, 2);
        if (level < 3 && tps >= EnterLevel3Tps)
            level = 3;
        if (level < 4 && tps >= EnterLevel4Tps)
            level = 4;
        if (level == 4 && tps < EnterLevel4Tps * SpeedExitRatio)
            level = 3;
        if (level == 3 && tps < EnterLevel3Tps * SpeedExitRatio)
            level = 2;
        return level;
    }

    /// <summary>
    /// 解析公开阶段与瞬时速度对应的动势档位 0–4：
    /// 优先用服务端 <c>SpeedGauge</c> 给出的 <paramref name="serverLevel"/>；
    /// 否则有 <paramref name="tps"/> 时按 <c>dsh-go</c> 阈值（&gt;0→2 / ≥30→3 / ≥75→4，支持滞回）；
    /// 再退回兼容旧版 <paramref name="cps"/>（&gt;0→2 / ≥8→3 / ≥24→4）。
    /// </summary>
    internal static int ResolveLevel(
        string phase,
        double? tps,
        double? cps,
        bool rateLimited,
        int? serverLevel = null,
        int currentLevel = 1)
    {
        string key = Normalize(phase);
        if (StillPhases.Contains(key) || (key == "retry" && rateLimited))
            return 0;
        if (!FlowPhases.Contains(key))
            return 1;
        if (serverLevel is >= 0 and <= 4)
            return serverLevel.Value;
        if (tps is { } tokPerSec && double.IsFinite(tokPerSec))
            return SpeedGaugeTarget(tokPerSec, currentLevel);
        if (cps is not { } charsPerSec || !double.IsFinite(charsPerSec) || charsPerSec <= 0)
            return 1;
        if (charsPerSec < 8)
            return 2;
        if (charsPerSec < 24)
            return 3;
        return 4;
    }

    /// <summary>
    /// 档位与瞬时思考速度 → 60 帧 MIT 鲸尾的连续目标播放倍率（基准 20fps = 1.0×）：
    /// <list type="bullet">
    /// <item>0 档（确认/停止/限流）：0.30×（对齐 <c>dsh-go</c> <c>rateOf(0) = 0.3</c>）；</item>
    /// <item>1 档（等首字/调工具/查技能，无流式速度）：0.50×（对齐 <c>dsh-go</c> <c>rateOf(1) = 0.5</c>）；</item>
    /// <item>2 档（慢速吐字，0–30 tok/s）：0.85×–1.35× 平滑递增；</item>
    /// <item>3 档（正常吐字，30–75 tok/s）：1.35×–2.00× 平滑递增；</item>
    /// <item>4 档（高速吐字，≥75 tok/s）：2.00×–2.80× 平滑递增封顶。</item>
    /// </list>
    /// </summary>
    internal static double TargetTailRate(int level, double? tps = null, double? cps = null)
    {
        int clamped = Math.Clamp(level, 0, 4);
        bool hasTps = tps is { } t && double.IsFinite(t) && t > 0;
        bool hasCps = cps is { } c && double.IsFinite(c) && c > 0;

        return clamped switch
        {
            <= 0 => 0.30,
            1 => 0.50,
            2 => hasTps
                ? 0.85 + 0.50 * Math.Clamp(tps!.Value / EnterLevel3Tps, 0.0, 1.0)
                : hasCps
                    ? 0.85 + 0.50 * Math.Clamp(cps!.Value / 8.0, 0.0, 1.0)
                    : 1.00,
            3 => hasTps
                ? 1.35 + 0.65 * Math.Clamp((tps!.Value - EnterLevel3Tps) / (EnterLevel4Tps - EnterLevel3Tps), 0.0, 1.0)
                : hasCps
                    ? 1.35 + 0.65 * Math.Clamp((cps!.Value - 8.0) / 16.0, 0.0, 1.0)
                    : 1.60,
            _ => hasTps
                ? 2.00 + 0.80 * Math.Clamp((tps!.Value - EnterLevel4Tps) / 75.0, 0.0, 1.0)
                : hasCps
                    ? 2.00 + 0.80 * Math.Clamp((cps!.Value - 24.0) / 36.0, 0.0, 1.0)
                    : 2.35,
        };
    }

    /// <summary>
    /// 描述一次公开活动状态。时间都是 epoch 毫秒；<paramref name="messageId"/> 参与轮播种子，
    /// 因此多问并发时每条弹幕的第一行文案各自独立。
    /// </summary>
    internal static DanmakuActivityReading Describe(
        string phase, long turnStartedAt, long phaseStartedAt, bool rateLimited, double? cps,
        bool firstThinking, string? toolName, string messageId, long nowMs, string? language,
        double? tps = null, int? serverLevel = null, int? resolvedLevel = null)
    {
        int lang = DanmakuLocale.LanguageIndex(language);
        string key = Normalize(phase);
        int labelIndex = LabelIndex(key);

        long clock = nowMs;
        long phaseAt = phaseStartedAt > 0 ? phaseStartedAt : 0;
        long turnAt = turnStartedAt > 0 ? turnStartedAt : phaseAt;
        if (turnAt > 0 && phaseAt > 0)
            phaseAt = Math.Max(turnAt, phaseAt);
        bool active = key != "idle";
        long elapsed = active && turnAt > 0 ? Math.Max(0, clock - turnAt) : 0;
        long phaseElapsed = active && phaseAt > 0 ? Math.Max(0, clock - phaseAt) : 0;
        long slot = phaseElapsed / SlotMs;
        int level = resolvedLevel is >= 0 and <= 4
            ? resolvedLevel.Value
            : ResolveLevel(key, tps, cps, rateLimited, serverLevel);

        var reading = new DanmakuActivityReading(
            At(Labels[labelIndex], lang), string.Empty, elapsed, phaseElapsed,
            level, active);
        _ = toolName; // 工具身份不进访客文案（站点同样只用固定句）。

        if (key is "tool" or "skill")
            return reading with { Text = At(key == "tool" ? FxTool[0] : FxSkill[0], lang) };

        if (!RotatingPhases.Contains(key))
            return reading;

        uint seed = Seed(messageId, turnAt, phaseAt);
        bool isRare = firstThinking && IsRareTurn(messageId, turnAt);

        Plan PlanFor(long index)
        {
            long age = index * SlotMs;
            long? at = phaseAt > 0 && phaseAt <= clock ? phaseAt + age : null;
            if (index == 0)
            {
                Plan? egg = FirstSlotEgg(key, firstThinking, isRare, at);
                if (egg is { } hit)
                    return hit;
            }
            // dsh-go: 抽中稀有彩蛋的这一整段首次思考都从稀有池轮换。
            if (key == "thinking" && isRare)
                return new Plan(PoolRare, "rare", null);
            return RotationPlan(key, age, at, rateLimited);
        }

        Plan currentPlan = PlanFor(slot);
        // dsh-go 优先级：首窗口彩蛋 > 长轮次提醒（10m/30m/整小时，持续 8s）> 常规轮换。
        if (!(slot == 0 && currentPlan.IsEgg) && turnAt > 0)
        {
            long turnAge = Math.Max(0, clock - turnAt);
            if (LongTurnReminder(turnAge, lang) is { } reminder)
                return reading with { Text = reminder };
        }

        // 奇数步避开前后两个偶数码位实际显示的文案（对齐 dsh-go _rotateAt 去重规则）。
        var avoid = new List<string>();
        if (currentPlan.FixedText is null && slot % 2 == 1)
        {
            foreach (long neighbour in new[] { slot - 1, slot + 1 })
            {
                if (neighbour < 0)
                    continue;
                Plan other = PlanFor(neighbour);
                avoid.Add(ChooseText(other, neighbour, seed, lang, []));
            }
        }

        return reading with { Text = ChooseText(currentPlan, slot, seed, lang, avoid) };
    }

    /// <summary>计时文案：<c>m:ss</c>，满一小时写 <c>h:mm:ss</c>；未知写 <c>–:––</c>。</summary>
    internal static string FormatElapsed(long ms)
    {
        if (ms < 0)
            return "–:––";
        long seconds = ms / 1000;
        long hours = seconds / 3600;
        long minutes = seconds / 60 % 60;
        long tail = seconds % 60;
        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:00}:{tail:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes}:{tail:00}");
    }

    private readonly record struct Plan(string[][] Pool, string Detail, string? FixedText, bool IsEgg = false);

    private static Plan? FirstSlotEgg(string phase, bool firstThinking, bool isRare, long? at)
    {
        if (phase != "thinking" || !firstThinking || at is not { } moment)
            return null;

        DateTimeOffset local = Local8(moment);
        if (LunarNewYearPool(local) is { } lunarPool)
            return new Plan(lunarPool, "lunar-new-year", null, IsEgg: true);

        string key = string.Create(CultureInfo.InvariantCulture, $"{local.Month:00}-{local.Day:00}");
        if (Holidays.TryGetValue(key, out string[][]? holidayPool))
            return new Plan(holidayPool, "holiday", null, IsEgg: true);

        if (isRare)
            return new Plan(PoolRare, "rare", null, IsEgg: true);

        if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            return new Plan(PoolWeekend, "weekend", null, IsEgg: true);

        return null;
    }

    private static string[][]? LunarNewYearPool(DateTimeOffset local)
    {
        var day = new DateOnly(local.Year, local.Month, local.Day);
        foreach ((int year, int month, int startDay) in LunarNewYearStarts)
        {
            var start = new DateOnly(year, month, startDay);
            int offset = day.DayNumber - start.DayNumber;
            if (offset is >= 0 and < 7)
            {
                int zodiacIndex = ((year - 4) % 12 + 12) % 12;
                string[] animal = Zodiacs[zodiacIndex];
                string[] zodiacRow =
                [
                    LunarZodiacTemplate[0].Replace("{animal}", animal[0], StringComparison.Ordinal),
                    LunarZodiacTemplate[1].Replace("{animal}", animal[1], StringComparison.Ordinal),
                    LunarZodiacTemplate[2].Replace("{animal}", animal[2], StringComparison.Ordinal),
                    LunarZodiacTemplate[3].Replace("{animal}", animal[3], StringComparison.Ordinal),
                ];
                return [.. PoolLunarNewYearBase, zodiacRow];
            }
        }
        return null;
    }

    /// <summary>长轮次提醒（10 分钟、半小时、之后每整小时，各显示 8 秒；对齐 <c>dsh-go</c> <c>longTurnReminder</c>）。</summary>
    private static string? LongTurnReminder(long turnAgeMs, int lang)
    {
        if (turnAgeMs >= HourMs)
        {
            long hours = turnAgeMs / HourMs;
            if (turnAgeMs - hours * HourMs < ReminderWindowMs)
            {
                return At(ReminderLongHour[0], lang).Replace("{hours}",
                    hours.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            }
            return null;
        }
        if (turnAgeMs >= 30 * MinuteMs && turnAgeMs < 30 * MinuteMs + ReminderWindowMs)
            return At(ReminderLong30m[0], lang);
        if (turnAgeMs >= 10 * MinuteMs && turnAgeMs < 10 * MinuteMs + ReminderWindowMs)
            return At(ReminderLong10m[0], lang);
        return null;
    }

    private static string[][] PoolFor(string key) => key switch
    {
        "waiting" => PoolWaiting,
        "writing" => PoolWriting,
        "retry" => PoolRetry,
        "compaction" => PoolCompaction,
        "rate-limit" => PoolRateLimit,
        "thinking-30s" => PoolThinking30s,
        "thinking-1m" => PoolThinking1m,
        "thinking-5m" => PoolThinking5m,
        _ => PoolThinking,
    };

    private static Plan RotationPlan(string phase, long phaseAge, long? at, bool rateLimited)
    {
        if (phase == "retry" && rateLimited)
            return new Plan(PoolRateLimit, "rate-limit", null);
        if (phase != "thinking")
            return new Plan(PoolFor(phase), phase, null);
        if (phaseAge >= 5 * MinuteMs)
            return new Plan(PoolThinking5m, "thinking-5m", null);
        if (phaseAge >= MinuteMs)
            return new Plan(PoolThinking1m, "thinking-1m", null);
        if (phaseAge >= 30_000)
            return new Plan(PoolThinking30s, "thinking-30s", null);
        if (at is { } moment && Local8(moment).Hour < 6)
            return new Plan(NightMerged, "thinking-night", null);
        return new Plan(PoolThinking, "thinking", null);
    }

    private static string ChooseText(Plan plan, long slot, uint seed, int lang, IReadOnlyList<string> avoid)
    {
        if (plan.FixedText is { } fixedText)
            return fixedText;
        string[][] pool = plan.Pool.Length > 0 ? plan.Pool : PoolThinking;
        if (pool.Length <= 2)
            return At(pool[(int)((MixSlot(seed, 0) + (ulong)Math.Max(0, slot)) % (ulong)pool.Length)], lang);
        uint start = MixSlot(seed, (uint)(slot & 0xFFFFFFFF)) % (uint)pool.Length;
        for (int step = 0; step < pool.Length; step++)
        {
            string candidate = At(pool[(start + step) % pool.Length], lang);
            if (!avoid.Contains(candidate, StringComparer.Ordinal))
                return candidate;
        }
        return At(pool[start], lang);
    }

    private static bool IsRareTurn(string messageId, long turnAt) =>
        turnAt > 0 && MixSlot(FoldClock(messageId) ^ FoldClock(turnAt), 0x5EEDu) % RareOdds == 0;

    private static uint Seed(string messageId, long turnAt, long phaseAt) =>
        MixSlot(FoldClock(messageId) ^ FoldClock(turnAt), FoldClock(phaseAt));

    /// <summary>对齐 <c>dsh-go</c> <c>mixSlot(seed, slot)</c> 的确定性 32 位雪崩混合。</summary>
    internal static uint MixSlot(uint seed, uint slot)
    {
        uint h = unchecked((seed * 0x9E3779B1u) ^ (slot * 0x85EBCA6Bu));
        h = unchecked((h ^ (h >> 15)) * 0x2545F491u);
        h = unchecked((h ^ (h >> 13)) * 0x9E3779B1u);
        return h ^ (h >> 16);
    }

    /// <summary>字符串 → 稳定的 32 位种子（不能用 string.GetHashCode：它每个进程都变）。</summary>
    private static uint FoldClock(string text)
    {
        uint hash = 2166136261u;
        foreach (char c in text)
        {
            hash ^= c;
            hash *= 16777619u;
        }
        return hash;
    }

    private static uint FoldClock(long value)
    {
        ulong bits = (ulong)value;
        uint low = (uint)(bits & 0xFFFFFFFFu);
        uint high = (uint)((bits >> 32) & 0xFFFFFFFFu);
        return low ^ unchecked(high * 0x27d4eb2du);
    }

    private static string At(string[] row, int lang) =>
        row.Length == 0 ? string.Empty : row[Math.Clamp(lang, 0, row.Length - 1)];
}

/// <summary>
/// <c>dsh-go</c> <c>SpeedGauge</c>（<c>run_pulse.dart</c>）的状态机实现：
/// 瞬时 <c>tps</c> → 档位 0–4，带 0.8× 滞回（30/24、75/60）与 900ms 最小停留时间，
/// 避免速度在线附近抖动时鲸尾反复换档。若服务端已给出 <c>level</c> 则直接跟随。
/// </summary>
internal sealed class DanmakuSpeedGauge
{
    private int _level = 1;
    private long _changedAtMs = long.MinValue;

    internal int Level => _level;

    internal int Update(string phase, double? tps, double? cps, bool rateLimited, int? serverLevel, long nowMs)
    {
        int target = DanmakuActivity.ResolveLevel(phase, tps, cps, rateLimited, serverLevel, _level);
        if (target == _level)
            return _level;

        // 服务端已做过迟滞，或切入/切出静止档位（0/1）时立即响应；仅在客户端用 tps 推算速度档位时套用 900ms 最小停留。
        bool applyDwell = serverLevel is null && target >= 2 && _level >= 2;
        if (applyDwell && _changedAtMs != long.MinValue && nowMs - _changedAtMs < DanmakuActivity.SpeedMinDwellMs)
            return _level;

        _level = target;
        _changedAtMs = nowMs;
        return _level;
    }

    internal void Reset()
    {
        _level = 1;
        _changedAtMs = long.MinValue;
    }
}

/// <summary>一次公开活动状态的显示结论。</summary>
internal readonly record struct DanmakuActivityReading(
    string Label,
    string Text,
    long TurnElapsedMs,
    long PhaseElapsedMs,
    int Level,
    bool Active);
