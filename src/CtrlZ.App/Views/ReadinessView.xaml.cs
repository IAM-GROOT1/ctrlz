// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 iam-groot1

using System.Windows;
using System.Windows.Controls;
using CtrlZ.App.ViewModels;

namespace CtrlZ.App.Views;

public partial class ReadinessView : UserControl
{
    public ReadinessView()
    {
        InitializeComponent();
    }

    private ReadinessViewModel? ViewModel => DataContext as ReadinessViewModel;

    private void Drift_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is { } viewModel)
        {
            viewModel.OpenDriftCommand.Execute(null);
        }
    }
}
