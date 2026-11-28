using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PharmaDocShare.Core.Protocol;

namespace PharmaDocShare.Client.Views;

public class FolderTreeNode : INotifyPropertyChanged
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string Icon { get; set; } = "📁";
    public bool CanWrite { get; set; } = true;
    public bool IsCurrentFolder { get; set; }
    public string StatusBadge { get; set; } = string.Empty;
    public bool HasStatusBadge => !string.IsNullOrEmpty(StatusBadge);

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded != value)
            {
                _isExpanded = value;
                OnPropertyChanged(nameof(IsExpanded));
            }
        }
    }

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged(nameof(IsSelected));
            }
        }
    }

    public ObservableCollection<FolderTreeNode> Children { get; } = [];
    public bool HasChildren => Children.Count > 0;

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}

public partial class MoveFolderPickerDialog : Window
{
    private readonly List<FolderInfo> _allFolders;
    private readonly int _currentFolderId;
    public int SelectedFolderId { get; private set; }
    public string SelectedFolderPath { get; private set; } = string.Empty;
    public string SelectedFolderName { get; private set; } = string.Empty;

    public MoveFolderPickerDialog(string fileName, List<FolderInfo> availableFolders, int currentFolderId)
    {
        InitializeComponent();
        TxtFileName.Text = $"Moving: {fileName}";
        _currentFolderId = currentFolderId;

        // Keep all real folders intact so parent-child relationships never break,
        // but exclude the virtual "Shared with Me" inbox and its internal per-user folders.
        _allFolders = (availableFolders ?? [])
            .Where(f => !string.IsNullOrWhiteSpace(f.FullPath) &&
                        !f.FullPath.Equals("/Company Documents/Shared with Me", StringComparison.OrdinalIgnoreCase) &&
                        !f.FullPath.StartsWith("/Company Documents/Shared with Me/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        RefreshFolderList(string.Empty);
    }

    private void RefreshFolderList(string query)
    {
        var tree = BuildTree(_allFolders, query);
        TvFolders.ItemsSource = tree;
    }

    private List<FolderTreeNode> BuildTree(List<FolderInfo> folders, string query)
    {
        var nodeMap = new Dictionary<string, FolderTreeNode>(StringComparer.OrdinalIgnoreCase);

        // 1. Create a node for every folder
        foreach (var f in folders)
        {
            if (string.IsNullOrWhiteSpace(f.FullPath)) continue;
            string normalizedPath = NormalizePath(f.FullPath);
            if (nodeMap.ContainsKey(normalizedPath)) continue;

            bool isCurrent = (f.Id == _currentFolderId);
            string icon = f.Name.EndsWith("Vault", StringComparison.OrdinalIgnoreCase) ? "👤" :
                          f.Name.Equals("Common Shared", StringComparison.OrdinalIgnoreCase) ? "🌐" :
                          f.Name.Equals("Shared with Me", StringComparison.OrdinalIgnoreCase) ? "👥" : "📁";

            var node = new FolderTreeNode
            {
                Id = f.Id,
                Name = f.Name,
                FullPath = normalizedPath,
                Icon = icon,
                CanWrite = f.CanWrite,
                IsCurrentFolder = isCurrent,
                StatusBadge = isCurrent ? "Current Location" : (!f.CanWrite ? "Read-Only" : string.Empty)
            };
            nodeMap[normalizedPath] = node;
        }

        // 2. Link children to parents based on path hierarchy
        var rootNodes = new List<FolderTreeNode>();

        var orderedFolders = folders
            .Where(f => !string.IsNullOrWhiteSpace(f.FullPath))
            .OrderBy(f => NormalizePath(f.FullPath).Split('/', StringSplitOptions.RemoveEmptyEntries).Length)
            .ToList();

        foreach (var f in orderedFolders)
        {
            string path = NormalizePath(f.FullPath);
            if (!nodeMap.TryGetValue(path, out var node)) continue;

            string parentPath = GetParentVirtualPath(path);

            if (string.IsNullOrEmpty(parentPath))
            {
                // Top-level workspace or root folder directly under /Company Documents
                if (!rootNodes.Contains(node))
                {
                    rootNodes.Add(node);
                }
            }
            else
            {
                // Find direct parent, or nearest ancestor in nodeMap
                FolderTreeNode? parentNode = null;
                string p = parentPath;
                while (!string.IsNullOrEmpty(p))
                {
                    if (nodeMap.TryGetValue(p, out parentNode))
                        break;
                    p = GetParentVirtualPath(p);
                }

                if (parentNode != null && parentNode != node)
                {
                    if (!parentNode.Children.Contains(node))
                    {
                        parentNode.Children.Add(node);
                    }
                }
                else
                {
                    // Fallback only if no ancestor at all exists
                    if (!rootNodes.Contains(node))
                    {
                        rootNodes.Add(node);
                    }
                }
            }
        }

        // 3. Sort root nodes (Personal Vault first, Workspaces A-Z, Shared) and sort children recursively
        SortTreeNodes(rootNodes);

        // 4. Auto-expand ancestors of the current folder so the user sees their current location in context
        ExpandAncestorsOfCurrent(rootNodes);

        // 5. Filter if query is provided
        if (!string.IsNullOrWhiteSpace(query))
        {
            var filteredRoots = new List<FolderTreeNode>();
            foreach (var root in rootNodes)
            {
                if (FilterAndCloneNode(root, query, out var filtered))
                {
                    filteredRoots.Add(filtered);
                }
            }
            return filteredRoots;
        }

        return rootNodes;
    }

    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        return "/" + path.Trim().Trim('/').Replace('\\', '/');
    }

    private static string GetParentVirtualPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        string clean = NormalizePath(path);
        int idx = clean.LastIndexOf('/');
        if (idx <= 0) return string.Empty;
        string parent = clean.Substring(0, idx);
        if (parent.Equals("/Company Documents", StringComparison.OrdinalIgnoreCase))
            return string.Empty; // Direct child of /Company Documents is a root workspace
        return parent;
    }

    private static void SortTreeNodes(List<FolderTreeNode> roots)
    {
        roots.Sort((a, b) =>
        {
            int scoreA = GetFolderPriority(a.Name);
            int scoreB = GetFolderPriority(b.Name);
            if (scoreA != scoreB) return scoreA.CompareTo(scoreB);
            return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        });

        foreach (var root in roots)
        {
            SortChildrenRecursively(root);
        }
    }

    private static int GetFolderPriority(string name)
    {
        if (name.EndsWith("Vault", StringComparison.OrdinalIgnoreCase)) return 0; // Personal vault first
        if (name.Equals("Common Shared", StringComparison.OrdinalIgnoreCase)) return 2;
        if (name.Equals("Shared with Me", StringComparison.OrdinalIgnoreCase)) return 3;
        return 1; // Workspaces
    }

    private static void SortChildrenRecursively(FolderTreeNode node)
    {
        if (node.Children.Count == 0) return;
        var sorted = node.Children.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
        node.Children.Clear();
        foreach (var c in sorted)
        {
            node.Children.Add(c);
            SortChildrenRecursively(c);
        }
    }

    private static bool ExpandAncestorsOfCurrent(IEnumerable<FolderTreeNode> nodes)
    {
        bool found = false;
        foreach (var node in nodes)
        {
            if (node.IsCurrentFolder)
            {
                node.IsExpanded = true;
                found = true;
            }
            if (ExpandAncestorsOfCurrent(node.Children))
            {
                node.IsExpanded = true;
                found = true;
            }
        }
        return found;
    }

    private static bool FilterAndCloneNode(FolderTreeNode original, string query, out FolderTreeNode filtered)
    {
        bool selfMatches = original.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                           original.FullPath.Contains(query, StringComparison.OrdinalIgnoreCase);

        filtered = new FolderTreeNode
        {
            Id = original.Id,
            Name = original.Name,
            FullPath = original.FullPath,
            Icon = original.Icon,
            CanWrite = original.CanWrite,
            IsCurrentFolder = original.IsCurrentFolder,
            StatusBadge = original.StatusBadge,
            IsExpanded = true
        };

        bool anyChildMatches = false;
        foreach (var child in original.Children)
        {
            if (FilterAndCloneNode(child, query, out var filteredChild))
            {
                filtered.Children.Add(filteredChild);
                anyChildMatches = true;
            }
        }

        return selfMatches || anyChildMatches;
    }

    private void TxtFilter_TextChanged(object sender, TextChangedEventArgs e)
    {
        RefreshFolderList(TxtFilter.Text.Trim());
    }

    private void TvFolders_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (TvFolders.SelectedItem is FolderTreeNode selected)
        {
            if (selected.IsCurrentFolder || selected.Id == _currentFolderId)
            {
                SelectedFolderId = 0;
                SelectedFolderPath = string.Empty;
                SelectedFolderName = string.Empty;
                TxtSelectedFolderDisplay.Text = $"⚠️ Already in '{selected.Name}' (Select a different destination)";
                BtnConfirmMove.IsEnabled = false;
                return;
            }

            if (!selected.CanWrite)
            {
                SelectedFolderId = 0;
                SelectedFolderPath = string.Empty;
                SelectedFolderName = string.Empty;
                TxtSelectedFolderDisplay.Text = $"🔒 Read-only folder: '{selected.Name}' (No write permission)";
                BtnConfirmMove.IsEnabled = false;
                return;
            }

            SelectedFolderId = selected.Id;
            SelectedFolderPath = selected.FullPath;
            SelectedFolderName = selected.Name;
            TxtSelectedFolderDisplay.Text = $"Destination: {selected.FullPath}";
            BtnConfirmMove.IsEnabled = true;
        }
        else
        {
            SelectedFolderId = 0;
            SelectedFolderPath = string.Empty;
            SelectedFolderName = string.Empty;
            TxtSelectedFolderDisplay.Text = "Select a folder above";
            BtnConfirmMove.IsEnabled = false;
        }
    }

    private void ConfirmMove_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedFolderId <= 0) return;
        DialogResult = true;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
        }
    }
}
