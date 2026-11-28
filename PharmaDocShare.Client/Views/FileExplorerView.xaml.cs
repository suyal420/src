using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using PharmaDocShare.Client.ViewModels;

namespace PharmaDocShare.Client.Views;

public partial class FileExplorerView : UserControl
{
    public FileExplorerView()
    {
        InitializeComponent();
        DataContextChanged += FileExplorerView_DataContextChanged;
    }

    private void FileExplorerView_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is FileExplorerViewModel oldVm)
        {
            oldVm.PropertyChanged -= ViewModel_PropertyChanged;
        }
        if (e.NewValue is FileExplorerViewModel newVm)
        {
            newVm.PropertyChanged += ViewModel_PropertyChanged;
        }
    }

    private void ViewModel_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileExplorerViewModel.IsAppLocked))
        {
            if (DataContext is FileExplorerViewModel vm && vm.IsAppLocked)
            {
                Dispatcher.InvokeAsync(() =>
                {
                    LockPasswordBox.Clear();
                    LockPasswordBox.Focus();
                });
            }
        }
    }

    private void ListViewItem_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListViewItem item && item.DataContext is FileItemViewModel file)
        {
            if (DataContext is FileExplorerViewModel vm)
            {
                vm.SelectedFile = file;
                if (vm.OpenFileCommand.CanExecute(file))
                {
                    vm.OpenFileCommand.Execute(file);
                }
            }
        }
    }

    private void BtnNewDocument_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.ContextMenu != null)
        {
            btn.ContextMenu.PlacementTarget = btn;
            btn.ContextMenu.Placement = PlacementMode.Bottom;
            btn.ContextMenu.IsOpen = true;
        }
    }

    private void BtnSidebarSettings_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.ContextMenu != null)
        {
            btn.ContextMenu.PlacementTarget = btn;
            btn.ContextMenu.Placement = PlacementMode.Top;
            btn.ContextMenu.IsOpen = true;
        }
    }

    private void TxtSearchBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (DataContext is FileExplorerViewModel vm && vm.HasRecentSearches && string.IsNullOrWhiteSpace(vm.SearchQuery))
        {
            vm.IsSearchHistoryOpen = true;
        }
    }

    private void LockPasswordBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is FileExplorerViewModel vm && sender is PasswordBox pb)
        {
            if (vm.UnlockAppCommand.CanExecute(pb))
            {
                vm.UnlockAppCommand.Execute(pb);
            }
        }
    }

    private static DateTime _lastFolderNavTime = DateTime.MinValue;

    private void FolderCheckBox_Click(object sender, MouseButtonEventArgs e)
    {
        // Allow checkbox to toggle selection without bubbling to folder navigation
        e.Handled = false;
    }

    private void FolderCard_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // If clicked directly on the CheckBox or inside it, do not navigate (selection only)
        if (e.OriginalSource is DependencyObject dep)
        {
            var cur = dep;
            while (cur != null && cur != sender)
            {
                if (cur is CheckBox) return;
                cur = System.Windows.Media.VisualTreeHelper.GetParent(cur);
            }
        }

        // 350ms debounce protects against fast double-click or release bleeding into newly rendered subfolder
        if ((DateTime.UtcNow - _lastFolderNavTime).TotalMilliseconds < 350)
        {
            e.Handled = true;
            return;
        }

        if (sender is FrameworkElement elem && elem.DataContext is FolderItemViewModel folder)
        {
            _lastFolderNavTime = DateTime.UtcNow;
            e.Handled = true;

            if (DataContext is FileExplorerViewModel vm && vm.NavigateFolderCommand.CanExecute(folder))
            {
                vm.NavigateFolderCommand.Execute(folder);
            }
        }
    }

    private void FolderCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        FolderCard_PreviewMouseLeftButtonUp(sender, e);
    }

    private void FolderCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Handled in MouseLeftButtonUp
    }

    private void FolderCard_Click(object sender, MouseButtonEventArgs e)
    {
        FolderCard_MouseLeftButtonUp(sender, e);
    }

    private void ListViewItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListViewItem item && item.DataContext is FileItemViewModel file)
        {
            item.IsSelected = true;
            item.Focus();
            if (DataContext is FileExplorerViewModel vm)
            {
                vm.SelectedFile = file;
            }
        }
    }

    private void GridCard_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement elem && elem.DataContext is FileItemViewModel file)
        {
            file.IsSelected = true;
            if (DataContext is FileExplorerViewModel vm)
            {
                vm.SelectedFile = file;
            }
        }
    }

    private void GridCard_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement elem && elem.DataContext is FileItemViewModel file)
        {
            if (DataContext is FileExplorerViewModel vm)
            {
                vm.SelectedFile = file;
                if (vm.OpenFileCommand.CanExecute(file))
                {
                    vm.OpenFileCommand.Execute(file);
                }
            }
        }
    }

    private void PwdCurrent_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is FileExplorerViewModel vm && sender is PasswordBox pb)
            vm.CurrentPasswordInput = pb.Password;
    }

    private void PwdNew_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is FileExplorerViewModel vm && sender is PasswordBox pb)
            vm.NewPasswordInput = pb.Password;
    }

    private void PwdConfirm_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is FileExplorerViewModel vm && sender is PasswordBox pb)
            vm.ConfirmPasswordInput = pb.Password;
    }
}
