using System.Windows;
using System.Windows.Controls;

namespace Sidecue.Desktop.Views.Overlay;

/// <summary>Displays an answer supplied by a session's view model.</summary>
public partial class AnswerView : UserControl
{
    public AnswerView()
    {
        InitializeComponent();
    }

    private void OnPageClick(object sender, RoutedEventArgs e) => AnswerScroll.ScrollToTop();
}
