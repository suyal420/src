using System.Windows;
using System.Windows.Input;

namespace PharmaDocShare.Views;

public partial class InputDialog : Window
{
    public string InputText { get; private set; } = string.Empty;

    public InputDialog(string title, string prompt, string defaultValue = "")
    {
        InitializeComponent();
        Title = title;
        TxtTitle.Text = title;
        TxtPrompt.Text = prompt;
        TxtInput.Text = defaultValue;
        TxtInput.SelectAll();
        Loaded += (_, _) => TxtInput.Focus();
    }

    private void Header_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left) DragMove();
    }

    private void Ok_Click(object sender, RoutedEventArgs e) => Confirm();
    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void TxtInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Confirm();
        if (e.Key == Key.Escape) DialogResult = false;
    }

    private void Confirm()
    {
        if (string.IsNullOrWhiteSpace(TxtInput.Text))
        {
            TxtError.Text = "Please enter a value.";
            TxtError.Visibility = Visibility.Visible;
            return;
        }
        InputText = TxtInput.Text.Trim();
        DialogResult = true;
    }
}
