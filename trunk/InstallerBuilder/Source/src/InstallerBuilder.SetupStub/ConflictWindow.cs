using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using InstallerBuilder.SetupStub.Services;

namespace InstallerBuilder.SetupStub;

// Диалог конфликта реестра: Да / Нет / Пропустить все / Отмена.
public sealed class ConflictWindow : Window
{
    public ConflictChoice Choice { get; private set; } = ConflictChoice.Cancel;

    public static ConflictChoice Ask(Window? owner, RegistryConflict conflict)
    {
        var window = new ConflictWindow(conflict);
        if (owner is not null && owner.IsVisible) window.Owner = owner;
        window.ShowDialog();
        return window.Choice;
    }

    private ConflictWindow(RegistryConflict conflict)
    {
        Title = "Конфликт настроек реестра";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Background = (Brush)Application.Current.Resources["WindowBackground"];

        var root = new Grid { Margin = new Thickness(24) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var title = new TextBlock
        {
            Text = "Значение реестра уже существует",
            FontSize = 19,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 10)
        };
        Grid.SetRow(title, 0);
        root.Children.Add(title);

        var message = new TextBlock
        {
            Text = $"Раздел: {conflict.Hive}\\{conflict.Key}\nПараметр: {conflict.Name}",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        Grid.SetRow(message, 1);
        root.Children.Add(message);

        var values = new Grid { Margin = new Thickness(0, 0, 0, 14) };
        values.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        values.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        values.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        values.Children.Add(ValueBox("Сейчас", conflict.Existing, 0));
        values.Children.Add(ValueBox("Будет записано", conflict.NewValue, 2));
        Grid.SetRow(values, 2);
        root.Children.Add(values);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(CreateButton("Да", ConflictChoice.Yes, true));
        buttons.Children.Add(CreateButton("Нет", ConflictChoice.No, false));
        buttons.Children.Add(CreateButton("Пропустить все", ConflictChoice.SkipAll, false));
        buttons.Children.Add(CreateButton("Отмена", ConflictChoice.Cancel, false));
        Grid.SetRow(buttons, 3);
        root.Children.Add(buttons);

        Content = root;
    }

    private static UIElement ValueBox(string caption, string value, int column)
    {
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock
        {
            Text = caption,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 4)
        });
        panel.Children.Add(new TextBox
        {
            Text = value,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            MinHeight = 48,
            MaxHeight = 120,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        Grid.SetColumn(panel, column);
        return panel;
    }

    private Button CreateButton(string text, ConflictChoice choice, bool primary)
    {
        var button = new Button
        {
            Content = text,
            MinWidth = 96,
            Padding = new Thickness(14, 7, 14, 7),
            Margin = new Thickness(8, 0, 0, 0)
        };
        if (primary) button.Style = (Style)Application.Current.Resources["PrimaryButton"];
        button.Click += (_, _) =>
        {
            Choice = choice;
            Close();
        };
        return button;
    }
}
