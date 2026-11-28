using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PharmaDocShare.Core.Protocol;

namespace PharmaDocShare.Client.Views;

/// <summary>
/// Share File Dialog — lets the current user pick colleagues to share a document with.
/// Recipients get Read + Write permissions ONLY. Delete is strictly prohibited.
/// </summary>
public partial class ShareFileDialog : Window
{
    private readonly List<UserDto> _colleagues;
    private readonly Dictionary<int, CheckBox> _checkBoxes = [];

    /// <summary>User IDs of selected recipients.</summary>
    public List<int> SelectedUserIds { get; private set; } = [];

    /// <summary>Optional share note.</summary>
    public string? ShareNote { get; private set; }

    public ShareFileDialog(string fileName, List<UserDto> colleagues)
    {
        InitializeComponent();
        _colleagues = colleagues;
        FileNameLabel.Text = $"File: {fileName}";
        BuildColleagueList();
    }

    private void BuildColleagueList()
    {
        UsersPanel.Children.Clear();
        _checkBoxes.Clear();

        // Group by department
        var grouped = _colleagues
            .OrderBy(u => u.Department)
            .ThenBy(u => u.FullName)
            .GroupBy(u => string.IsNullOrWhiteSpace(u.Department) ? "General" : u.Department);

        foreach (var group in grouped)
        {
            // Department header
            var header = new TextBlock
            {
                Text = $"  {group.Key}",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(71, 85, 105)),
                Margin = new Thickness(0, 10, 0, 4)
            };
            UsersPanel.Children.Add(header);

            foreach (var user in group)
            {
                var border = new Border
                {
                    Background = System.Windows.Media.Brushes.Transparent,
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 5, 8, 5),
                    Margin = new Thickness(0, 1, 0, 1)
                };

                border.MouseEnter += (s, e) => border.Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(243, 244, 246));
                border.MouseLeave += (s, e) => border.Background = System.Windows.Media.Brushes.Transparent;

                var cb = new CheckBox
                {
                    Margin = new Thickness(0, 0, 0, 2),
                    Padding = new Thickness(6, 2, 0, 0),
                    FontSize = 13,
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = string.IsNullOrWhiteSpace(user.FullName) ? user.Username : user.FullName,
                                FontSize = 13,
                                FontWeight = FontWeights.SemiBold,
                                Foreground = new System.Windows.Media.SolidColorBrush(
                                    System.Windows.Media.Color.FromRgb(31, 41, 55))
                            },
                            new TextBlock
                            {
                                Text = $"  (@{user.Username})",
                                FontSize = 11,
                                Foreground = new System.Windows.Media.SolidColorBrush(
                                    System.Windows.Media.Color.FromRgb(107, 114, 128)),
                                VerticalAlignment = VerticalAlignment.Center
                            }
                        }
                    },
                    Tag = user.Id
                };

                _checkBoxes[user.Id] = cb;
                border.Child = cb;
                UsersPanel.Children.Add(border);
            }
        }
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        bool anyUnchecked = _checkBoxes.Values.Any(cb => cb.IsChecked != true);
        foreach (var cb in _checkBoxes.Values)
            cb.IsChecked = anyUnchecked;
        SelectAllBtn.Content = anyUnchecked ? "Deselect All" : "Select All";
    }

    private void Share_Click(object sender, RoutedEventArgs e)
    {
        SelectedUserIds = _checkBoxes
            .Where(kv => kv.Value.IsChecked == true)
            .Select(kv => kv.Key)
            .ToList();
        ShareNote = string.IsNullOrWhiteSpace(NoteBox.Text) ? null : NoteBox.Text.Trim();
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            DragMove();
    }
}
