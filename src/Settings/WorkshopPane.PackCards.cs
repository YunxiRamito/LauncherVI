using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class WorkshopPane
{
    internal Func<bool>? CardMotionAllowed { get; set; }
    private bool CardMotionEnabled => _animateDetails && CardMotionAllowed?.Invoke() != false;

    private (int Count, long Bytes) PackBaseline(WorkshopPack pack)
    {
        try
        {
            // Required components can themselves require otherwise optional components.
            var required = WorkshopPackPlanner.Plan(pack, null, [], [], _language).Downloads;
            return (required.Count, required.Sum(part => part.SizeBytes));
        }
        catch (InvalidOperationException)
        {
            // An incompatible selection is explained by the picker. Never advertise a
            // download size for that selection or let one entry hide the whole catalog.
            return (pack.Components.Count(part => part.Required), 0);
        }
    }

    private Border CardBadge(string label, bool accent)
    {
        return new Border
        {
            Background = accent ? _accentSoftBrush : null,
            BorderBrush = accent ? _accentBrush : _lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 1, 5, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = label,
                Foreground = accent ? _onAccentSoftBrush : _textBrush,
                FontSize = 12,
                MaxLines = 1,
                TextTrimming = TextTrimming.CharacterEllipsis
            }
        };
    }

    private Grid CardHeading(WorkshopItem item, string title)
    {
        string kind = item.Pack is not null
            ? PackText("MOD包", "MOD包", "MOD Pack", "MODパック")
            : item.Kind == "mod" ? "MOD" : KindLabel(item.Kind);
        var badge = CardBadge(kind, item.Pack is not null);
        var heading = new Grid { ColumnSpacing = 6 };
        heading.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        heading.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = _textBrush,
            VerticalAlignment = VerticalAlignment.Center,
            MaxLines = 1,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(badge, 1);
        heading.Children.Add(badge);
        return heading;
    }

    private void AddCardSummary(Grid layout, WorkshopItem item, bool installed, int mandatory,
        int prerequisites, List<string> details)
    {
        var tags = new LauncherRankBadgeWrapPanel();
        void Add(string text, bool accent = false) => tags.Children.Add(CardBadge(text, accent));
        string Count(string format, int value) => string.Format(CultureInfo.CurrentCulture, format, value);

        if (item.Pack is { } pack)
        {
            string required = Count(PackText("必装 {0}", "必裝 {0}", "{0} required", "必須 {0}"), mandatory);
            string optional = Count(PackText("可选 {0}", "可選 {0}", "{0} optional", "任意 {0}"), pack.Components.Count - mandatory);
            Add(required);
            Add(optional);
            details.Add(required + " · " + optional);
            if (pack.Layout == "ursa-v2")
            {
                Add(PackText("公服免卡密", "公服免卡密", "Public server · no key needed", "公開サーバーはキー不要"), true);
                details.Add(PackText("单机授权可在管理组件中激活", "單機授權可在管理元件中啟用",
                    "Activate single-player in Manage components", "シングルプレイの認証は構成の管理から行えます"));
            }
            else if (CanShowPackActivation(item))
            {
                Add(PackText("联网激活", "連線啟用", "Online auth", "オンライン認証"), true);
                details.Add(PackText("首次使用需联网激活", "首次使用需連線啟用", "First use requires online activation",
                    "初回はオンライン認証が必要です"));
            }
        }
        else
        {
            if (installed) Add(T("workshopModRepoInstalled", "已安装"), true);
            if (prerequisites > 0)
                Add(Count(PackText("前置 {0}", "前置 {0}", "Requires {0}", "前提 {0}"), prerequisites));
            if (item.Kind == "mod" && item.TargetRepos.Count > 0)
                Add(Count(PackText("适配 {0} 仓", "適配 {0} 倉", "Ports {0}", "対応 {0} 件"), item.TargetRepos.Count));
            else if (item.Kind == "mod")
                Add(PackText("适配待确认", "適配待確認", "Port unverified", "対応未確認"));
        }

        // The auto-sized strip sits directly over the action row irrespective of description length.
        Grid.SetRow(tags, layout.RowDefinitions.Count - 1);
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.Children.Add(tags);
    }

    private TextBlock CardDownloads(WorkshopItem item, out string label)
    {
        string count = item.Downloads.ToString("N0", CultureInfo.CurrentCulture);
        label = string.Format(CultureInfo.CurrentCulture,
            PackText("下载次数 {0}", "下載次數 {0}", "Downloads {0}", "ダウンロード数 {0}"), count);
        var text = new TextBlock
        {
            Text = "↓ " + count,
            FontSize = 12,
            Foreground = _mutedBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        AutomationProperties.SetName(text, label);
        ToolTipService.SetToolTip(text, label);
        return text;
    }

    private Grid StackPackCard(Border card, string id)
    {
        // Only paint the two exposed edges. Full sheet fills would tint the translucent front card.
        Border Sheet(TranslateTransform transform, int depth) => new()
        {
            Margin = new Thickness(12 * depth, 0, 0, 16 * depth),
            CornerRadius = card.CornerRadius,
            BorderBrush = _accentBrush,
            BorderThickness = new Thickness(0, 2.5, 2.5, 0),
            Opacity = depth == 1 ? .56 : .32,
            IsHitTestVisible = false,
            RenderTransform = transform
        };
        var near = new TranslateTransform { X = 3, Y = -3 };
        var far = new TranslateTransform { X = 6, Y = -6 };
        var stack = new Grid { Children = { Sheet(far, 2), Sheet(near, 1), card } };
        AutomationProperties.SetAutomationId(stack, $"WorkshopPackCard_{id}");
        if (CardMotionEnabled) LauncherButtonMotion.AttachFade(stack, 167);
        bool hover = false, focus = false, spread = false;
        Storyboard? motion = null;

        void Update()
        {
            bool animate = CardMotionEnabled;
            bool next = animate && (hover || focus);
            if (spread == next) return;
            spread = next;
            double start = near.X;
            motion?.Stop();
            double distance = spread ? 4 : 3;
            near.X = distance;
            near.Y = -distance;
            far.X = 2 * distance;
            far.Y = -far.X;
            if (!animate || !card.IsLoaded) return;

            var board = new Storyboard();
            void Move(TranslateTransform target, string property, double scale)
            {
                var slide = new DoubleAnimation
                {
                    From = start * scale, To = distance * scale,
                    Duration = TimeSpan.FromMilliseconds(167),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    FillBehavior = FillBehavior.Stop
                };
                Storyboard.SetTarget(slide, target);
                Storyboard.SetTargetProperty(slide, property);
                board.Children.Add(slide);
            }
            Move(near, nameof(TranslateTransform.X), 1);
            Move(near, nameof(TranslateTransform.Y), -1);
            Move(far, nameof(TranslateTransform.X), 2);
            Move(far, nameof(TranslateTransform.Y), -2);
            motion = board;
            board.Begin();
        }

        card.PointerEntered += (_, _) => { hover = true; Update(); };
        card.PointerExited += (_, _) => { hover = false; Update(); };
        card.GotFocus += (_, e) => { focus = e.OriginalSource is Control { FocusState: FocusState.Keyboard }; Update(); };
        card.LostFocus += (_, _) => { focus = false; Update(); };
        card.Unloaded += (_, _) =>
        {
            motion?.Stop();
            motion = null;
            hover = focus = false;
            Update();
        };
        return stack;
    }
}
