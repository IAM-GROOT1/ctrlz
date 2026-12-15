// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace CtrlZ.App.Views;

public enum DialogOutcome
{
    Primary,
    Secondary,
    Cancel
}

public sealed class DialogResult
{
    public DialogOutcome Outcome { get; init; } = DialogOutcome.Cancel;
    public string? InputText { get; init; }
    public bool IsChecked { get; init; }

    /// <summary>Whether each of the choices was ticked, in the order given.</summary>
    public IReadOnlyList<bool> Choices { get; init; } = [];
}

public partial class DialogWindow : Window
{
    public DialogWindow()
    {
        InitializeComponent();
        Services.TextScale.Apply(this);
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Result = Make(DialogOutcome.Cancel);
                Close();
            }
        };
        Loaded += (_, _) =>
        {
            if (InputPanel.Visibility == Visibility.Visible)
            {
                InputBox.Focus();
                InputBox.SelectAll();
            }
            else
            {
                PrimaryButton.Focus();
            }
        };
    }

    public DialogResult Result { get; private set; } = new();

    public void Configure(
        string title,
        string message,
        string primary,
        string? secondary,
        string? inputLabel,
        string? initialInput,
        string? checkText,
        bool danger,
        bool isChecked = false,
        IReadOnlyList<(string Text, bool Ticked)>? choices = null)
    {
        TitleText.Text = title;
        MessageText.Text = message;
        PrimaryButton.Content = primary;
        PrimaryButton.Style = (Style)FindResource(danger ? "Button.Danger" : "Button.Primary");
        if (string.IsNullOrWhiteSpace(secondary))
        {
            SecondaryButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            SecondaryButton.Content = secondary;
        }

        if (inputLabel is not null)
        {
            InputPanel.Visibility = Visibility.Visible;
            InputLabel.Text = inputLabel;
            InputBox.Text = initialInput ?? string.Empty;
        }

        if (checkText is not null)
        {
            ExtraCheckBox.Visibility = Visibility.Visible;
            ExtraCheckBox.Content = checkText;
            ExtraCheckBox.IsChecked = isChecked;
        }

        if (choices is { Count: > 0 })
        {
            ChoicePanel.Visibility = Visibility.Visible;
            foreach (var (text, ticked) in choices)
            {
                var box = new CheckBox
                {
                    Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
                    IsChecked = ticked,
                    Margin = new Thickness(0, 4, 0, 4)
                };
                System.Windows.Automation.AutomationProperties.SetName(box, text);
                ChoicePanel.Children.Add(box);
            }
        }
    }

    private DialogResult Make(DialogOutcome outcome) => new()
    {
        Outcome = outcome,
        InputText = InputBox.Text,
        IsChecked = ExtraCheckBox.IsChecked == true,
        Choices = ChoicePanel.Children.OfType<CheckBox>().Select(box => box.IsChecked == true).ToList()
    };

    private void Primary_Click(object sender, RoutedEventArgs e)
    {
        Result = Make(DialogOutcome.Primary);
        Close();
    }

    private void Secondary_Click(object sender, RoutedEventArgs e)
    {
        Result = Make(DialogOutcome.Secondary);
        Close();
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Result = Make(DialogOutcome.Cancel);
        Close();
    }
}
