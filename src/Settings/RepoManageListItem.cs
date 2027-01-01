using System.ComponentModel;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>
/// 「设置 → 仓库」左侧已安装仓库列表的一行视图模型。
/// 选中态与悬停态跟随数据项本身，避免 <see cref="Microsoft.UI.Xaml.Controls.ListView"/>
/// 容器复用时串行或露出 WinUI 默认生硬选框。
/// </summary>
internal sealed class RepoManageListItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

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
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedPillVisibility)));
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

    internal string Repo { get; init; } = string.Empty;
    internal string Title { get; init; } = string.Empty;
    private string _currentLine = string.Empty;
    internal string CurrentLine
    {
        get => _currentLine;
        set
        {
            if (_currentLine == value) return;
            _currentLine = value;
            PropertyChanged?.Invoke(this, new(nameof(CurrentLine)));
            PropertyChanged?.Invoke(this, new(nameof(PickerName)));
        }
    }
    internal string PickerId => AutomationId + "_Build";
    internal string PickerLabel { get; init; } = string.Empty;
    internal string PickerName => $"{Title} · {CurrentLine}\n{PickerLabel}";
    internal Visibility PickerVisibility { get; init; }
    internal string MetaLine { get; init; } = string.Empty;
    internal string Status { get; init; } = string.Empty;
    internal string Brands { get; init; } = string.Empty;
    internal string SearchHaystack { get; init; } = string.Empty;
    internal ImageSource? Icon { get; init; }

    internal Brush? NormalCardBrush { get; init; }
    internal Brush? HoverCardBrush { get; init; }
    internal Brush? SelectedCardBrush { get; init; }
    internal Brush? NormalCardBorderBrush { get; init; }
    internal Brush? SelectedCardBorderBrush { get; init; }

    internal CornerRadius CardCornerRadius { get; init; }
    internal CornerRadius IconCornerRadius { get; init; }
    internal CornerRadius ChipCornerRadius { get; init; }
    internal CornerRadius PillCornerRadius =>
        ChipCornerRadius.TopLeft > 0 ? new CornerRadius(1.5) : new CornerRadius(0);

    internal Visibility IconVisibility => Icon is null ? Visibility.Collapsed : Visibility.Visible;
    internal Visibility FallbackVisibility => Icon is null ? Visibility.Visible : Visibility.Collapsed;
    internal Visibility SelectedPillVisibility => _isSelected ? Visibility.Visible : Visibility.Collapsed;

    internal Brush? CardBackground => _isSelected
        ? SelectedCardBrush ?? NormalCardBrush
        : _isHovered
            ? HoverCardBrush ?? NormalCardBrush
            : NormalCardBrush;

    internal Brush? CardBorderBrush => _isSelected || _isHovered
        ? SelectedCardBorderBrush ?? NormalCardBorderBrush
        : NormalCardBorderBrush;

    internal string AutomationName =>
        string.IsNullOrEmpty(Brands)
            ? $"{Title} · {CurrentLine} · {MetaLine} · {Status}"
            : $"{Title} · {CurrentLine} · {MetaLine} · {Status} · {Brands}";

    internal string AutomationId
    {
        get
        {
            var builder = new StringBuilder("RepositoryManageRow_", Repo.Length + 20);
            foreach (char ch in Repo)
                builder.Append(char.IsLetterOrDigit(ch) ? ch : '-');
            return builder.ToString();
        }
    }
}
