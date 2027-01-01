using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>一级仓库列表的视觉分组（如「● 已部署   3」「更多仓库   6」）；组头不参与键盘焦点。</summary>
internal sealed class LauncherRepositoryPickerGroup : List<LauncherRepositoryPickerItem>
{
    internal string Title { get; init; } = string.Empty;
    internal string CountText { get; init; } = string.Empty;
    internal string AccessibleName => CountText.Length > 0 ? $"{Title} {CountText}" : Title;
    internal Brush? TitleBrush { get; init; }
    internal Brush? CountBrush { get; init; }
    internal Brush? DotBrush { get; init; }
    internal Visibility DotVisibility { get; init; } = Visibility.Collapsed;
    internal Visibility TopDividerVisibility { get; init; } = Visibility.Collapsed;
}

/// <summary>
/// 仓库面板的一行数据（仓库页 = 一个仓库，构建日期页 = 一个版本）。
/// 面板用 <see cref="ListView"/> 承载它，键盘导航交给平台，所以这里只负责"这一行长什么样"，
/// 以及给读屏用的名字和 AutomationId。
/// </summary>
internal sealed class LauncherRepositoryPickerItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    // 展开状态与选中底纹跟随数据项，避免 ListView 复用容器时把状态带到别的行。
    private bool _summaryExpanded;
    private bool _notesExpanded;
    private bool _isSelected;
    private bool _isHovered;

    internal bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardBackground)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardBorderBrush)));
        }
    }

    internal bool IsHovered
    {
        get => _isHovered;
        set
        {
            if (_isHovered == value)
                return;
            _isHovered = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardBackground)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardBorderBrush)));
        }
    }

    internal Brush? NormalCardBrush { get; init; }
    internal Brush? HoverCardBrush { get; init; }
    internal Brush? SelectedCardBrush { get; init; }
    internal Brush? NormalCardBorderBrush { get; init; }
    internal Brush? SelectedCardBorderBrush { get; init; }

    internal Brush? CardBackground => RequiresLauncherUpdate ? NormalCardBrush : _isSelected
        ? SelectedCardBrush ?? NormalCardBrush
        : _isHovered
            ? HoverCardBrush ?? NormalCardBrush
            : NormalCardBrush;
    internal Brush? CardBorderBrush => !RequiresLauncherUpdate && (_isSelected || _isHovered)
        ? SelectedCardBorderBrush ?? NormalCardBorderBrush
        : NormalCardBorderBrush;

    internal bool IsVersionItem { get; init; }
    internal bool PreviewOnly { get; init; }
    internal Visibility NavigationVisibility => PreviewOnly ? Visibility.Collapsed : Visibility.Visible;
    internal bool Retired { get; init; }

    /// <summary>展开 / 收起时的轻量回调（由面板用来同步音效、记忆展开态并平滑调整浮窗高度）。</summary>
    internal Action<LauncherRepositoryPickerItem, bool>? OnToggleChanged { get; init; }

    internal string ExpandText { get; init; } = string.Empty;
    internal string CollapseText { get; init; } = string.Empty;
    internal string NotesExpandText { get; init; } = string.Empty;
    internal string NotesCollapseText { get; init; } = string.Empty;
    internal IReadOnlyList<string> Notes { get; init; } = [];
    internal string NotesText { get; init; } = string.Empty;

    /// <summary>一级页紧跟在仓库名后的已装版本号（含前置间隔，如 <c>  v0.6.3 中文版</c>）；未装为空。</summary>
    internal string InlineVersionText { get; init; } = string.Empty;

    internal string RecommendationText { get; init; } = string.Empty;
    internal bool IsRecommended => RecommendationText.Length > 0;
    // Create each visual on demand. A recycled container must never inherit another row's badge.
    internal Func<UIElement>? RecommendationFactory { get; init; }
    internal UIElement? RecommendationBadge => RecommendationFactory?.Invoke();
    internal Visibility RecommendationVisibility => IsRecommended ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>版本号与已下架标记的语义画刷（在线绿 / 已下架暖琥珀）。</summary>
    internal Brush? VersionTagBrush { get; init; }

    /// <summary>一级页底部元信息行显示的已装版本号（兼容旧字段检查）。</summary>
    internal string InstalledVersionLabel { get; init; } = string.Empty;

    internal bool SummaryExpanded => _summaryExpanded;
    internal bool NotesExpanded => _notesExpanded;
    internal double SummaryChevronAngle => _summaryExpanded ? 180 : 0;
    internal double NotesChevronAngle => _notesExpanded ? 180 : 0;

    internal int TitleLines => !IsVersionItem && _summaryExpanded ? 0 : 1;
    internal TextTrimming TitleTrim => !IsVersionItem && _summaryExpanded ? TextTrimming.None : TextTrimming.CharacterEllipsis;
    internal int SummaryLines => _summaryExpanded ? 0 : 1;
    internal TextTrimming SummaryTrim => _summaryExpanded ? TextTrimming.None : TextTrimming.CharacterEllipsis;

    internal Visibility RepoRowVisibility => IsVersionItem ? Visibility.Collapsed : Visibility.Visible;
    internal Visibility VersionRowVisibility => IsVersionItem ? Visibility.Visible : Visibility.Collapsed;
    internal Visibility InlineVersionVisibility =>
        !IsVersionItem && !IsRecommended && InlineVersionText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    internal Visibility RecommendedVersionVisibility =>
        IsRecommended && InlineVersionText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    internal string LauncherRequirement { get; init; } = string.Empty;
    internal string LauncherUpdateText { get; init; } = string.Empty;
    internal bool RequiresLauncherUpdate => LauncherRequirement.Length > 0;
    internal Visibility LauncherUpdateVisibility => RequiresLauncherUpdate ? Visibility.Visible : Visibility.Collapsed;
    internal double VersionOpacity => RequiresLauncherUpdate ? 0.56 : 1;
    internal string LauncherUpdateId => $"RepositoryPickerUpdateLauncher_{Repo}_{Version}";
    internal string LauncherUpdateName => $"{LauncherUpdateText} · {Title} · {LauncherRequirement}";
    internal bool CanUninstall => IsVersionItem && (Retired || RequiresLauncherUpdate) && Installed;
    internal Visibility UninstallVisibility => CanUninstall ? Visibility.Visible : Visibility.Collapsed;
    internal string UninstallText { get; init; } = string.Empty;
    internal string UninstallName => $"{UninstallText} · {Title}";
    internal string UninstallId => $"RepositoryPickerUninstall_{Repo}_{Version}";

    internal Visibility SummaryRowVisibility =>
        !IsVersionItem && !string.IsNullOrWhiteSpace(Summary) ? Visibility.Visible : Visibility.Collapsed;
    internal Visibility SummaryToggleVisibility =>
        !IsVersionItem && !string.IsNullOrWhiteSpace(Summary) ? Visibility.Visible : Visibility.Collapsed;
    internal string SummaryToggleText => _summaryExpanded ? CollapseText : ExpandText;
    internal string SummaryToggleGlyph => _summaryExpanded ? "\uE70E" : "\uE70D";
    internal string SummaryToggleName => $"{SummaryToggleText} · {Title}";

    internal Visibility RepoMetaRowVisibility =>
        !IsVersionItem && (Brands.Length > 0 || !string.IsNullOrWhiteSpace(Summary))
            ? Visibility.Visible
            : Visibility.Collapsed;

    internal Visibility NotesToggleVisibility =>
        IsVersionItem && Notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    internal Visibility NotesExpandedVisibility =>
        IsVersionItem && _notesExpanded && Notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    internal string NotesToggleText => _notesExpanded ? NotesCollapseText : NotesExpandText;
    internal string NotesToggleGlyph => _notesExpanded ? "\uE70E" : "\uE70D";
    internal string NotesToggleName => $"{NotesToggleText} · {Title}";

    internal void SetSummaryExpandedSilent(bool expanded) => _summaryExpanded = expanded;
    internal void SetNotesExpandedSilent(bool expanded) => _notesExpanded = expanded;

    internal void ToggleSummary() => ToggleSummary(deferCollapseLines: false);

    internal void ToggleSummary(bool deferCollapseLines)
    {
        _summaryExpanded = !_summaryExpanded;
        if (_summaryExpanded || !deferCollapseLines)
            CommitSummaryLines();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SummaryToggleText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SummaryToggleGlyph)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SummaryToggleName)));
        OnToggleChanged?.Invoke(this, _summaryExpanded);
    }

    /// <summary>简介收起动画结束后再落回单行截断，避免动画第 0 帧文字直接跳成省略号。</summary>
    internal void CommitSummaryLines()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TitleLines)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TitleTrim)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SummaryLines)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SummaryTrim)));
    }

    internal void ToggleNotes()
    {
        if (Notes.Count == 0)
            return;
        _notesExpanded = !_notesExpanded;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NotesExpandedVisibility)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NotesToggleText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NotesToggleGlyph)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NotesToggleName)));
        OnToggleChanged?.Invoke(this, _notesExpanded);
    }

    /// <summary>仓库页是 <c>owner/name</c>，构建日期页是 <c>owner/name|版本</c>。</summary>
    internal string Key { get; init; } = string.Empty;

    internal string Repo { get; init; } = string.Empty;
    internal string Version { get; init; } = string.Empty;
    internal string Title { get; init; } = string.Empty;
    internal string Summary { get; init; } = string.Empty;
    internal string Status { get; init; } = string.Empty;
    internal Brush? StatusBrush { get; init; }
    internal Brush? StatusBackground { get; init; }

    internal string StatusGlyph { get; init; } = string.Empty;
    internal string StatusLabel { get; init; } = string.Empty;
    internal Brush? StatusBorderBrush { get; init; }

    /// <summary>行内圆角：跟随启动器的圆角 / 直角设置。</summary>
    internal CornerRadius ChipCornerRadius { get; init; }
    internal CornerRadius IconCornerRadius { get; init; }
    internal CornerRadius CardCornerRadius { get; init; }
    internal CornerRadius DotCornerRadius { get; init; }
    internal string Brands { get; init; } = string.Empty;
    internal ImageSource? Icon { get; init; }
    internal string IconPath { get; init; } = string.Empty;
    internal bool Installed { get; init; }
    internal bool Deployable { get; init; }

    /// <summary>
    /// 「这次有更新、而且用户还没点开过」——只在仓库页出现，点开（进版本页）即视为已读。
    /// 判定与快照都在 <see cref="LauncherRepositorySeenStore"/> 里。
    /// </summary>
    internal bool IsNew { get; init; }

    /// <summary>标记文字（四语词条 <c>repositoryNewBadge</c>；当前四种语言都写 NEW）。</summary>
    internal string NewBadgeText { get; init; } = string.Empty;

    internal Brush? NewBadgeBrush { get; init; }
    internal Brush? NewBadgeBackground { get; init; }

    internal Visibility IconVisibility => Icon is null ? Visibility.Collapsed : Visibility.Visible;
    internal Visibility FallbackVisibility => Icon is null ? Visibility.Visible : Visibility.Collapsed;
    internal Visibility BrandsVisibility => Brands.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    internal Visibility NewBadgeVisibility =>
        IsNew && NewBadgeText.Length > 0 && NewBadgeBrush is not null ? Visibility.Visible : Visibility.Collapsed;
    internal Visibility NewDotVisibility =>
        !IsVersionItem && IsNew && NewBadgeBrush is not null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>读屏念这一行时用的完整描述：标题、仓库、状态、显卡标签，有新更新时补一句。</summary>
    internal string AutomationName => BuildAutomationName();

    private string BuildAutomationName()
    {
        string title = IsRecommended ? $"{Title} · {RecommendationText}" : Title;
        string body = Brands.Length == 0
            ? $"{title} · {Repo} · {Status}"
            : $"{title} · {Repo} · {Status} · {Brands}";
        return NewBadgeVisibility == Visibility.Visible ? $"{body} · {NewBadgeText}" : body;
    }

    /// <summary>稳定 AutomationId：只留字母数字，其余统一变成 <c>-</c>。</summary>
    internal string AutomationId
    {
        get
        {
            var builder = new System.Text.StringBuilder("RepositoryRow_", Key.Length + 14);
            foreach (char character in Key)
                builder.Append(char.IsLetterOrDigit(character) ? character : '-');
            return builder.ToString();
        }
    }
}
