using System.Globalization;

namespace LauncherV.Danmaku;

/// <summary>
/// 「哦鲸鲸」思考状态的公开文案与计时引擎，逐条对照站点 <c>assets/danmaku-activity.js</c>（528 行）移植：
/// 阶段标题（四语）、<c>tool</c> / <c>skill</c> 固定副标题、限流退避提示、按
/// <c>(messageId, floor(阶段已过时间 / 4000))</c> 稳定选句的 4 秒轮播副标题池，
/// 覆盖常规 waiting / thinking / writing、夜间、长考（≥30s / ≥1m / ≥5m）、首次思考的周末 / 节日 / 稀有句，
/// 以及长轮次提醒。计时侧给出「本轮 m:ss」「本步 m:ss」。
///
/// 与站点的差异（启动器侧）：
/// <list type="bullet">
/// <item>站点把 <c>messageId</c> 换成 <c>turnStartedAt/phaseStartedAt</c> 做种子；这里按要求把
/// <c>messageId</c> 也折进种子，多问并发时同一条弹幕的文案仍互相独立；</item>
/// <item>站点农历新年彩蛋依赖 <c>Intl.DateTimeFormat(calendar: 'chinese')</c>，启动器没有等价 API，未移植；</item>
/// <item>工具调用次数 / 上次工具结果彩蛋依赖 <c>toolCount</c> / <c>lastTool</c>，公开 SSE 载荷里没有这两个字段，未移植。</item>
/// </list>
/// </summary>
internal static class DanmakuActivity
{
    /// <summary>轮播步长（站点 <c>SLOT_MS</c>）。</summary>
    internal const long SlotMs = 4000;

    private const long MinuteMs = 60_000;
    private const long HourMs = 60 * MinuteMs;

    /// <summary>参与轮播的阶段。</summary>
    private static readonly HashSet<string> RotatingPhases = ["waiting", "thinking", "writing", "retry", "compaction"];

    /// <summary>有动势（思考 / 输出）的阶段。</summary>
    private static readonly HashSet<string> FlowPhases = ["thinking", "writing"];

    private static readonly HashSet<string> StillPhases = ["approval", "question", "stopping"];

    // 每行：简体中文、繁體中文、English、日本語（官方站点 danmaku-activity.js 的同一套文案）。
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

    private static readonly string[][] FxTool =
    [
        ["让我看看“工具”", "讓我看看“工具”", "Let me check the “tool”", "「ツール」を見てみます"],
    ];

    private static readonly string[][] FxSkill =
    [
        ["每天都会提升自己", "每天都會提升自己", "I get a little better every day", "毎日少しずつ成長します"],
    ];

    private static readonly string[][] PoolWaiting =
    [
        ["等第一句浮上来", "等第一句浮上來", "Waiting for the first line to surface", "最初の一文が浮かぶのを待っています"],
        ["回复还没起笔", "回覆還沒起筆", "The reply has yet to begin", "まだ返信は始まっていません"],
        ["等开场那几个字", "等開場那幾個字", "Waiting for the opening words", "書き出しの言葉を待っています"],
        ["给回复留一拍", "給回覆留一拍", "Giving the reply a beat to start", "返信が始まるまで、ひと呼吸"],
        ["第一行还在路上", "第一行還在路上", "The first line is still on its way", "最初の一行はまだ届いていません"],
        ["等字落到屏幕上", "等字落到螢幕上", "Waiting for words to reach the screen", "画面に文字が現れるのを待っています"],
        ["回声还没抵达", "回聲還沒抵達", "No echo yet", "こだまはまだ返ってきません"],
        ["冒个泡，等开场", "冒個泡，等開場", "A small bubble before the reply", "返信を待ちながら、泡をひとつ"],
        ["等水面泛起波纹", "等水面泛起波紋", "Waiting for the first ripple", "最初の波紋を待っています"],
        ["等一句话靠岸", "等一句話靠岸", "Waiting for a sentence to come ashore", "一文が岸に着くのを待っています"],
        ["等回复开头", "等回覆開頭", "Waiting for the reply to open", "返信の始まりを待っています"],
        ["这一轮刚开始", "這一輪剛開始", "This turn is just getting started", "このやり取りは始まったばかりです"],
        ["等候首字", "等候首字", "Waiting for the first character", "最初の一文字を待っています"],
        ["先留出一行空白", "先留出一行空白", "Leaving a blank line for now", "ひとまず一行、空けておきます"],
        ["等文字露个头", "等文字露個頭", "Waiting for a few words to peek out", "文字が顔を出すのを待っています"],
        ["这会儿还没出字", "這會兒還沒出字", "Nothing has been written yet", "文字はまだ表示されていません"],
    ];

    private static readonly string[][] PoolThinking =
    [
        ["先把问题理顺", "先把問題理順", "Making sense of the question", "まずは質問を整理しています"],
        ["想一个好懂的开头", "想一個好懂的開頭", "Looking for an easy way to start", "わかりやすい書き出しを考えています"],
        ["在几种说法间挑一挑", "在幾種說法間挑一挑", "Weighing a few ways to say it", "いくつかの言い方を比べています"],
        ["把重点和细节分开", "把重點和細節分開", "Separating the key point from the details", "要点と細部を分けています"],
        ["试着从另一头想", "試著從另一頭想", "Looking at it from the other end", "反対側から考えてみています"],
        ["给这个问题多想一步", "給這個問題多想一步", "Thinking one step further", "もう一歩先まで考えています"],
        ["把线头接起来", "把線頭接起來", "Connecting the loose ends", "ばらばらの糸をつないでいます"],
        ["先找个切入点", "先找個切入點", "Finding a way into the question", "質問への取っかかりを探しています"],
        ["把零散的想法排排队", "把零散的想法排排隊", "Lining up a few scattered thoughts", "散らばった考えを並べています"],
        ["留意容易说错的地方", "留意容易說錯的地方", "Watching for easy mistakes", "間違えやすいところに注意しています"],
        ["琢磨该从哪一句讲起", "琢磨該從哪一句講起", "Considering the first sentence", "どの一文から始めるか考えています"],
        ["想想怎么说得更清楚", "想想怎麼說得更清楚", "Looking for a clearer explanation", "もっとはっきり伝える方法を考えています"],
        ["掂量哪些细节有用", "掂量哪些細節有用", "Considering which details would help", "どの細部が役立つか考えています"],
        ["先把问题拆开看", "先把問題拆開看", "Taking the question one piece at a time", "質問を小さく分けて考えています"],
        ["换个角度问一遍", "換個角度問一遍", "Rephrasing the question for a fresh look", "問いを別の言葉に置き換えています"],
        ["想一个贴切的例子", "想一個貼切的例子", "Considering a useful example", "ぴったりの例を考えています"],
        ["先把范围想明白", "先把範圍想明白", "Figuring out what the answer needs to cover", "どこまで答えるか考えています"],
        ["琢磨先讲哪一部分", "琢磨先講哪一部分", "Deciding which part to tackle first", "どの話から始めるか考えています"],
        ["别让旁枝抢了重点", "別讓旁枝搶了重點", "Keeping tangents out of the way", "話が本筋からそれないように考えています"],
        ["让想法先沉一沉", "讓想法先沉一沉", "Giving the ideas a moment to settle", "考えが落ち着くまで、ひと呼吸"],
        ["顺着话题往下想", "順著話題往下想", "Following the thread of the question", "話題の流れに沿って考えています"],
        ["想一个简练的说法", "想一個簡練的說法", "Looking for a concise way to put it", "短く伝える言い方を考えています"],
        ["给不确定的地方留余地", "給不確定的地方留餘地", "Leaving room for what is uncertain", "不確かなことは断言しないよう考えています"],
        ["试试把几条线并起来", "試試把幾條線並起來", "Bringing a few strands together", "いくつかの筋道を一つにまとめています"],
        ["想想怎样接上这一问", "想想怎樣接上這一問", "Working out how to respond to this question", "この問いにどう返すか考えています"],
        ["找找没留意到的角度", "找找沒留意到的角度", "Looking for a perspective I may have missed", "見落とした視点がないか考えています"],
        ["给复杂的事找个简单讲法", "給複雜的事找個簡單講法", "Finding a simple way to explain a tricky idea", "難しい話を簡単に説明する方法を考えています"],
        ["想想哪一步容易卡住", "想想哪一步容易卡住", "Considering where an explanation might get tricky", "説明のつまずきやすいところを考えています"],
        ["先给回复搭个框架", "先給回覆搭個框架", "Sketching an outline for the reply", "返信の骨組みを考えています"],
        ["把前后顺序理清", "把前後順序理清", "Putting the ideas in a sensible order", "考えを伝える順番を整理しています"],
        ["在脑海里打个草稿", "在腦海裡打個草稿", "Drafting the reply in my head", "頭の中で下書きしています"],
        ["准备一条清晰的主线", "準備一條清晰的主線", "Finding a clear throughline", "話を通す一本の筋を探しています"],
        ["把容易混淆的事分开", "把容易混淆的事分開", "Separating things that are easy to mix up", "混同しやすいことを分けています"],
        ["想想怎样答得不绕弯", "想想怎樣答得不繞彎", "Trying for a direct answer", "遠回りせず答える方法を考えています"],
        ["找找问题里的关节", "找找問題裡的關節", "Looking for the hinge of the question", "問いの急所を探しています"],
        ["在细节里找方向", "在細節裡找方向", "Taking a cue from the details", "細部を手がかりに考えています"],
        ["琢磨一句话能讲多清楚", "琢磨一句話能講多清楚", "Seeing what one sentence could explain", "一文でどこまで伝えられるか考えています"],
        ["把题目放平了再看", "把題目放平了再看", "Taking a step back from the question", "問いから少し引いて見直しています"],
        ["从要回答的那一条想起", "從要回答的那一條想起", "Starting with what was actually asked", "聞かれたことから考え始めています"],
        ["想想要不要分成两段", "想想要不要分成兩段", "Considering whether to split the answer in two", "答えを二段に分けるか考えています"],
        ["先想读到这里的人会疑惑什么", "先想讀到這裡的人會疑惑什麼", "Thinking about what a reader might ask next", "読む人が次に疑問に思うことを考えています"],
    ];

    private static readonly string[][] PoolNight =
    [
        ["夜航一小段", "夜航一小段", "A short swim through the night", "夜の海を少し泳ぎます"],
        ["悄悄想，不吵海面", "悄悄想，不吵海面", "Thinking without disturbing the water", "水面を騒がせず、そっと考えています"],
        ["借一点月光理思路", "借一點月光理思路", "Borrowing a little moonlight to think", "月明かりを借りて考えています"],
        ["夜深了，思绪还在游", "夜深了，思緒還在游", "Late night, and the thoughts are still swimming", "夜更けも考えごとは泳いでいます"],
        ["把浪声调小", "把浪聲調小", "Turning down the sound of the waves", "波の音を少し小さく"],
        ["夜里也留一盏灯", "夜裡也留一盞燈", "Keeping a light on after midnight", "真夜中も明かりをひとつ"],
        ["夜色安静，问题慢慢想", "夜色安靜，問題慢慢想", "A quiet night for working through a question", "静かな夜に、問いをゆっくり考えています"],
        ["鲸鲸开了盏夜灯", "鯨鯨開了盞夜燈", "The whale has a night-light on", "クジラは常夜灯をつけました"],
        ["深夜这轮还在想", "深夜這輪還在想", "Still thinking on the late shift", "夜更けのこの問い、まだ考えています"],
        ["星光下给思路转个弯", "星光下給思路轉個彎", "Taking a turn under the stars", "星明かりの下で、考えの向きを変えています"],
        ["今晚的思路还醒着", "今晚的思路還醒著", "These thoughts are still awake tonight", "今夜の考えごとは、まだ起きています"],
    ];

    private static readonly string[][] PoolThinking30s =
    [
        ["想了半分钟，还在梳理", "想了半分鐘，還在梳理", "Half a minute in, still sorting things out", "30秒経過、まだ整理しています"],
        ["这轮的思路还没收拢", "這一輪的思路還沒收攏", "The ideas are still coming together", "考えはまだまとまりきっていません"],
        ["还在斟酌怎样说清楚", "還在斟酌怎樣說清楚", "Still considering how to say it clearly", "伝え方をまだ練っています"],
        ["再理一理前后顺序", "再理一理前後順序", "Still working out what comes first", "話す順番をもう少し考えています"],
        ["还在收拢零散的思路", "還在收攏零散的思路", "Gathering the remaining loose threads", "散らばった考えをまだまとめています"],
        ["先顾好容易漏掉的地方", "先顧好容易漏掉的地方", "Giving easily missed points another look", "見落としやすい点をもう一度見ています"],
        ["还在找一句合适的开场", "還在找一句合適的開場", "Still looking for the right opening line", "ふさわしい書き出しをまだ探しています"],
        ["这题值得多绕半圈", "這題值得多繞半圈", "This question merits another look", "この問いをもう少し回り込んで見ています"],
        ["还在分辨哪些话该先说", "還在分辨哪些話該先說", "Still deciding what to say first", "何から伝えるか、まだ考えています"],
        ["思绪还在水下打转", "思緒還在水下打轉", "The thoughts are still circling underwater", "考えごとがまだ水の中を巡っています"],
    ];

    private static readonly string[][] PoolThinking1m =
    [
        ["过了一分钟，这轮还在想", "過了一分鐘，這一輪還在想", "A minute in, and still thinking", "1分経過、まだ考えています"],
        ["这次多花点时间理头绪", "這次多花點時間理頭緒", "Taking longer to untangle this one", "この問いは整理に時間がかかっています"],
        ["还没想好怎么把话讲直", "還沒想好怎麼把話講直", "Still looking for a direct explanation", "もっとまっすぐ伝える方法を探しています"],
        ["几个角度还在比较", "幾個角度還在比較", "Still comparing a few perspectives", "いくつかの視点をまだ比べています"],
        ["这一段思考已经过了一分钟", "這一段思考已經過了一分鐘", "This stretch of thinking has passed a minute", "この思考は開始から1分を過ぎました"],
        ["主线还需要再理一遍", "主線還需要再理一遍", "The main thread still needs work", "話の筋をもう一度整理しています"],
        ["还在拿捏解释的分寸", "還在拿捏解釋的分寸", "Still deciding how much to explain", "どこまで説明するか、まだ考えています"],
        ["试着把容易混淆的地方想透", "試著把容易混淆的地方想透", "Working through the trickier distinctions", "混同しやすい点をもう少し考えています"],
        ["这趟思考游得有点远", "這趟思考游得有點遠", "A longer swim for this train of thought", "今回の考えごとは少し遠泳です"],
        ["还在找最有用的切入点", "還在找最有用的切入點", "Still looking for the best approach", "どこから手をつけるか、まだ考えています"],
    ];

    private static readonly string[][] PoolThinking5m =
    [
        ["已思考五分钟，仍未结束", "已思考五分鐘，仍未結束", "Five minutes in, still thinking", "思考開始から5分、まだ続いています"],
        ["这轮耗时较长，仍在思考", "這一輪耗時較長，仍在思考", "This is a long turn; thinking continues", "時間のかかる問いです。まだ考えています"],
        ["还没从这段深水里浮上来", "還沒從這段深水裡浮上來", "Still in the deeper waters of this question", "まだ問いの深いところを泳いでいます"],
        ["继续琢磨怎么讲得简明", "繼續琢磨怎麼講得簡明", "Still working on a concise explanation", "簡潔な伝え方を引き続き考えています"],
        ["这回得多留些时间", "這回得多留些時間", "This one needs more time", "この問いにはもう少し時間が必要です"],
        ["思路还没到能落笔的时候", "思路還沒到能落筆的時候", "The thoughts aren't ready to write yet", "まだ書き出せるほど考えがまとまっていません"],
        ["这一趟还在深水区", "這一趟還在深水區", "This swim is still in deep water", "もう少し深場を泳いでいます"],
        ["还有几个关键点在斟酌", "還有幾個關鍵點在斟酌", "Still weighing a few key points", "いくつかの要点をまだ見比べています"],
        ["这题还在慢慢理", "這題還在慢慢理", "Still taking this question piece by piece", "この問いを少しずつ考え続けています"],
        ["思考迟迟没收尾", "思考遲遲沒收尾", "Still working through a long train of thought", "考えがまだまとまりません"],
    ];

    private static readonly string[][] PoolWriting =
    [
        ["回复已经起笔", "回覆已經起筆", "The reply is taking shape", "返信を書き始めました"],
        ["一字一句写下去", "一字一句寫下去", "Writing a sentence at a time", "一文ずつ書き進めています"],
        ["把想法写成几句话", "把想法寫成幾句話", "Putting the ideas into words", "考えをいくつかの文にしています"],
        ["这行字正在往前走", "這行字正在往前走", "This line is moving along", "この行を書き進めています"],
        ["让句子接着句子", "讓句子接著句子", "Linking one sentence to the next", "文を一つずつつないでいます"],
        ["回复还在往外冒字", "回覆還在往外冒字", "Words are still bubbling up", "返信の文字がぽこぽこ出ています"],
        ["边写边理顺句子", "邊寫邊理順句子", "Smoothing out the sentences as I go", "書きながら文を整えています"],
        ["把重点写进回复", "把重點寫進回覆", "Writing the main point into the reply", "要点を返信に書き込んでいます"],
        ["接着把这一段写完", "接著把這一段寫完", "Working through this paragraph", "この段落を書き進めています"],
        ["想法正落到屏幕上", "想法正落到螢幕上", "The ideas are making it onto the screen", "考えが画面の上で言葉になっています"],
        ["回复正在逐行展开", "回覆正在逐行展開", "The reply is unfolding line by line", "返信が一行ずつ続いています"],
        ["一边措辞，一边往下写", "一邊措辭，一邊往下寫", "Choosing words while writing on", "言葉を選びながら書き進めています"],
        ["把这一句写清楚", "把這一句寫清楚", "Making this sentence clear", "この一文をわかりやすく書いています"],
        ["沿着这一句继续写", "沿著這一句繼續寫", "Continuing from this sentence", "この一文から先を書き続けています"],
    ];

    private static readonly string[][] PoolRetry =
    [
        ["等下一次尝试", "等下一次嘗試", "Waiting for the next attempt", "次の試行を待っています"],
        ["间隔一会儿再试", "間隔一會兒再試", "Pausing before trying again", "間をおいてから再試行します"],
        ["重试前先等一等", "重試前先等一等", "Holding before the retry", "再試行までもう少し待っています"],
    ];

    private static readonly string[][] PoolRateLimit =
    [
        ["请求频率受限，等待重试", "請求頻率受限，等待重試", "Rate limited; waiting to retry", "頻度制限のため再試行待ち"],
        ["触发限流，暂缓下一次请求", "觸發限流，暫緩下一次請求", "Pausing the next request after a rate limit", "頻度制限がかかり、次のリクエストを待っています"],
        ["限流中，稍后再尝试", "限流中，稍後再嘗試", "Waiting out the rate limit", "頻度制限が解けるのを待っています"],
    ];

    private static readonly string[][] PoolCompaction =
    [
        ["把上下文整理成短记", "把上下文整理成短記", "Condensing the context into notes", "文脈を短いメモにまとめています"],
        ["给后面的对话腾点空间", "給後面的對話騰點空間", "Making room for the rest of the conversation", "この先の会話のために余白を作っています"],
        ["把之前的内容收短一些", "把之前的內容收短一些", "Shortening the earlier context", "これまでの文脈を短くしています"],
        ["正在整理上下文要点", "正在整理上下文要點", "Picking out the key points in context", "文脈の要点を整理しています"],
        ["给这轮留一个简短的提要", "給這一輪留一個簡短的提要", "Making a brief summary for this turn", "今回のやり取りを短くまとめています"],
    ];

    private static readonly string[][] PoolWeekend =
    [
        ["周末好，先想想这一问", "週末好，先想想這一問", "Happy weekend. Let's think this through", "よい週末を。まずはこの問いを考えます"],
        ["周末水面，冒个泡", "週末水面，冒個泡", "A weekend bubble from the water", "週末の水面に、泡ひとつ"],
        ["周末的第一圈波纹", "週末的第一圈波紋", "The first ripple of a weekend thought", "週末の考えごと、最初の波紋"],
        ["周末也留一点好奇心", "週末也留一點好奇心", "A little curiosity for the weekend", "週末にも、小さな好奇心を"],
        ["周末，给这个问题留一席", "週末，給這個問題留一席", "Making space for this weekend question", "週末のひと席を、この問いに"],
        ["一条周末问候从水面路过", "一條週末問候從水面路過", "A weekend hello drifting by", "水面を流れる週末のあいさつ"],
        ["周末先挥挥鳍", "週末先揮揮鰭", "A fin wave for the weekend", "週末のごあいさつに、ひれをひと振り"],
        ["周末的思路慢慢浮上来", "週末的思路慢慢浮上來", "Weekend thoughts float to the surface", "週末の考えがゆっくり浮かんできます"],
        ["愿你周末有一点空闲", "願你週末有一點空閒", "Hope your weekend has a moment to spare", "週末に少しのんびりできますように"],
    ];

    private static readonly string[][] PoolRare =
    [
        ["今天这串泡泡排成了省略号", "今天這串泡泡排成了省略號", "The bubbles have lined up into an ellipsis", "泡が並んで三点リーダーになりました"],
        ["脑海里有一只逆泳的逗号", "腦海裡有一隻逆泳的逗號", "A comma is swimming upstream in my thoughts", "考えの中で読点が逆泳ぎしています"],
        ["思路拐弯时记得打鳍", "思路拐彎時記得打鰭", "Remember to signal with a fin before turning", "考えが曲がるときは、ひれで合図"],
        ["借问号当一次小鱼钩", "借問號當一次小魚鉤", "Borrowing a question mark as a fishhook", "疑問符を小さな釣り針に借ります"],
        ["深海的标点都是防水的", "深海的標點都是防水的", "Punctuation is waterproof in the deep sea", "深海の句読点は、どれも防水です"],
        ["这一拍送给路过的海星", "這一拍送給路過的海星", "This beat goes out to a passing starfish", "このひと呼吸は、通りすがりのヒトデへ"],
        ["先替句号晾一晾尾巴", "先替句號晾一晾尾巴", "Letting the full stop dry its tail", "句点のしっぽを少し乾かしています"],
        ["今天的括号像一双贝壳", "今天的括號像一雙貝殼", "Today's brackets look like a pair of shells", "今日の括弧は貝殻のようです"],
        ["冒个泡，不算标点", "冒個泡，不算標點", "A bubble doesn't count as punctuation", "泡ひとつは、句読点に数えません"],
        ["一枚顿号在浪尖冲浪", "一枚頓號在浪尖衝浪", "A little comma is surfing a wave", "小さな読点が波に乗っています"],
        ["思路潜水，字还在岸上", "思路潛水，字還在岸上", "Thoughts dive while the words stay ashore", "考えは潜り、文字は岸で待っています"],
        ["给这串泡泡留一个空格", "給這串泡泡留一個空格", "Leaving a little space between the bubbles", "泡の列に空白をひとつ残します"],
    ];

    /// <summary>公历固定节日彩蛋（站点 <c>HOLIDAYS</c> 的 11 个键，农历新年依赖中文历法，未移植）。</summary>
    private static readonly Dictionary<string, string[]> Holidays = new(StringComparer.Ordinal)
    {
        ["01-01"] = ["新年好，今日从一问开始", "新年好，今日從一問開始", "Happy New Year. Starting with a question", "あけましておめでとうございます。まずはこの問いから"],
        ["02-14"] = ["情人节，送你一颗小小的心", "情人節，送你一顆小小的心", "A little heart for Valentine's Day", "バレンタインに、小さなハートを"],
        ["03-14"] = ["白色情人节，回赠一声问候", "白色情人節，回贈一聲問候", "A little hello in return for White Day", "ホワイトデーに、ささやかなお返しのごあいさつ"],
        ["04-01"] = ["愚人节，这句问候是真的", "愚人節，這句問候是真的", "April Fools' Day. This hello is real", "エイプリルフールですが、このあいさつは本物です"],
        ["05-01"] = ["劳动节，愿你有空歇一歇", "勞動節，願你有空歇一歇", "Happy May Day. Hope you get a breather", "メーデー、ひと息つけますように"],
        ["06-01"] = ["儿童节，给好奇心放个假", "兒童節，給好奇心放個假", "A day off for curiosity on Children's Day", "国際子どもの日。好奇心にもお休みを"],
        ["10-24"] = ["程序员节，给写代码的人留个气泡", "程式設計師節，給寫程式的人留個氣泡", "A bubble for everyone who codes today", "10月24日、コードを書く人に泡をひとつ"],
        ["10-31"] = ["万圣夜，是气泡不是鬼影", "萬聖夜，是氣泡不是鬼影", "Happy Halloween. Just bubbles, no ghosts", "ハロウィーン。おばけではなく泡です"],
        ["12-24"] = ["平安夜，送来一个安静的气泡", "平安夜，送來一個安靜的氣泡", "A quiet bubble for Christmas Eve", "クリスマスイブに、静かな泡をひとつ"],
        ["12-25"] = ["圣诞快乐，愿今天暖一点", "聖誕快樂，願今天暖一點", "Merry Christmas. Hope your day feels warm", "メリークリスマス。暖かい一日になりますように"],
        ["12-31"] = ["今年最后一天，留一句问候", "今年最後一天，留一句問候", "A hello on the last day of the year", "今年最後の日に、ごあいさつを"],
    };

    private static readonly string[][] ReminderLong10m =
    [
        ["本轮已持续 10 分钟", "本輪已持續 10 分鐘", "This turn has been running for 10 minutes", "このやり取りは開始から10分が経過しました"],
    ];

    private static readonly string[][] ReminderLong30m =
    [
        ["这轮已到半小时，仍未结束", "這一輪已到半小時，仍未結束", "Half an hour in, and the turn is still open", "開始から30分、まだ終了していません"],
    ];

    private static readonly string[][] ReminderLongHour =
    [
        ["本轮已持续 {hours} 小时", "本輪已持續 {hours} 小時", "Still on this turn · {hours} h elapsed", "このやり取りは開始から{hours}時間が経過しました"],
    ];

    /// <summary>把 epoch 毫秒夹进 2000–2100 再转北京时间：服务端时间戳坏掉也不会抛范围异常。</summary>
    private static DateTimeOffset Local8(long milliseconds)
    {
        long clamped = Math.Clamp(milliseconds, MinEpochMs, MaxEpochMs);
        return DateTimeOffset.FromUnixTimeMilliseconds(clamped).ToOffset(TimeSpan.FromHours(8));
    }

    private static readonly long MinEpochMs =
        new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private static readonly long MaxEpochMs =
        new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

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

    /// <summary>该阶段有没有可用文案（否则只显示标题）。</summary>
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
    /// 描述一次公开活动状态。时间都是 epoch 毫秒；<paramref name="messageId"/> 参与轮播种子，
    /// 因此多问并发时每条弹幕的第一行文案各自独立。
    /// </summary>
    internal static DanmakuActivityReading Describe(
        string phase, long turnStartedAt, long phaseStartedAt, bool rateLimited, double? cps,
        bool firstThinking, string? toolName, string messageId, long nowMs, string? language)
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

        var reading = new DanmakuActivityReading(
            At(Labels[labelIndex], lang), string.Empty, elapsed, phaseElapsed,
            Level(key, cps, rateLimited), active);
        _ = toolName; // 工具身份不进访客文案（站点同样只用固定句）。

        if (key is "tool" or "skill")
            return reading with { Text = At(key == "tool" ? FxTool[0] : FxSkill[0], lang) };

        if (!RotatingPhases.Contains(key))
            return reading;

        uint seed = Seed(messageId, turnAt, phaseAt);

        Plan PlanFor(long index)
        {
            long age = index * SlotMs;
            long? at = phaseAt > 0 && phaseAt <= clock ? phaseAt + age : null;
            if (index == 0)
            {
                Plan? egg = FirstSlotEgg(key, firstThinking, at, lang, seed);
                if (egg is { } hit)
                    return hit;
            }
            if (at is { } moment && turnAt > 0)
            {
                Plan? reminder = LongTurn(moment - turnAt, lang);
                if (reminder is { } note)
                    return note;
            }
            return RotationPlan(key, age, at, rateLimited);
        }

        Plan plan = PlanFor(slot);

        // 奇数步避开前后两个偶数码位已经显示过的文案（站点同样的去重规则）。
        var avoid = new List<string>();
        if (plan.FixedText is null && slot % 2 == 1)
        {
            foreach (long neighbour in new[] { slot - 1, slot + 1 })
            {
                if (neighbour < 0)
                    continue;
                Plan other = PlanFor(neighbour);
                avoid.Add(ChooseText(other, neighbour, seed, lang, []));
            }
        }

        return reading with { Text = ChooseText(plan, slot, seed, lang, avoid) };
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

    /// <summary>动势等级 0–4（站点 <c>animationLevel</c>；0 = 呼吸感、1 = 正常、2–4 = 逐级加速）。</summary>
    private static int Level(string phase, double? cps, bool rateLimited)
    {
        if (StillPhases.Contains(phase) || (phase == "retry" && rateLimited))
            return 0;
        if (!FlowPhases.Contains(phase) || cps is not { } speed || speed <= 0)
            return 1;
        if (speed < 8)
            return 2;
        if (speed < 24)
            return 3;
        return 4;
    }

    private readonly record struct Plan(string[][] Pool, string Detail, string? FixedText);

    private static Plan? FirstSlotEgg(string phase, bool firstThinking, long? at, int lang, uint seed)
    {
        if (phase != "thinking" || !firstThinking || at is not { } moment)
            return null;

        DateTimeOffset local = Local8(moment);
        string key = string.Create(CultureInfo.InvariantCulture, $"{local.Month:00}-{local.Day:00}");
        if (Holidays.TryGetValue(key, out string[]? holiday))
            return new Plan(PoolRare, "holiday", At(holiday, lang));

        if (seed % 150 == 0)
            return new Plan(PoolRare, "rare", At(PoolRare[Hash32(seed ^ 0xa511e9b3) % (uint)PoolRare.Length], lang));

        if (local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            return new Plan(PoolWeekend, "weekend", At(PoolWeekend[seed % (uint)PoolWeekend.Length], lang));

        return null;
    }

    private static Plan? LongTurn(long turnAge, int lang)
    {
        if (turnAge >= 10 * MinuteMs && turnAge < 10 * MinuteMs + SlotMs)
            return new Plan(ReminderLong10m, "long-10m", At(ReminderLong10m[0], lang));
        if (turnAge >= 30 * MinuteMs && turnAge < 30 * MinuteMs + SlotMs)
            return new Plan(ReminderLong30m, "long-30m", At(ReminderLong30m[0], lang));
        if (turnAge >= HourMs && turnAge % HourMs < SlotMs)
            return new Plan(ReminderLongHour, "long-hour",
                At(ReminderLongHour[0], lang).Replace("{hours}", (turnAge / HourMs).ToString(CultureInfo.InvariantCulture),
                    StringComparison.Ordinal));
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

    private static readonly string[][] NightMerged = [.. PoolThinking, .. PoolNight];

    private static string ChooseText(Plan plan, long slot, uint seed, int lang, IReadOnlyList<string> avoid)
    {
        if (plan.FixedText is { } fixedText)
            return fixedText;
        string[][] pool = plan.Pool.Length > 0 ? plan.Pool : PoolThinking;
        uint start = Hash32(seed + (uint)(FoldClock(slot) * 0x9e3779b9u)) % (uint)pool.Length;
        for (int step = 0; step < pool.Length; step++)
        {
            string candidate = At(pool[(start + step) % pool.Length], lang);
            if (!avoid.Contains(candidate, StringComparer.Ordinal))
                return candidate;
        }
        return At(pool[start], lang);
    }

    private static uint Seed(string messageId, long turnAt, long phaseAt) =>
        Hash32(FoldClock(messageId) ^ (FoldClock(turnAt) + (uint)(FoldClock(phaseAt) * 0x9e3779b9u)));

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
        return low ^ (high * 0x27d4eb2du);
    }

    private static uint Hash32(uint value)
    {
        uint h = value;
        h = (h ^ (h >> 16)) * 0x7feb352du;
        h = (h ^ (h >> 15)) * 0x846ca68bu;
        return h ^ (h >> 16);
    }

    private static string At(string[] row, int lang) =>
        row.Length == 0 ? string.Empty : row[Math.Clamp(lang, 0, row.Length - 1)];
}

/// <summary>一次公开活动状态的显示结论。</summary>
internal readonly record struct DanmakuActivityReading(
    string Label,
    string Text,
    long TurnElapsedMs,
    long PhaseElapsedMs,
    int Level,
    bool Active);
