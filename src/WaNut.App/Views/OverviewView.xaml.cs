using System.Windows;
using System.Windows.Controls;
using WaNut.App.ViewModels;

namespace WaNut.App.Views;

public partial class OverviewView : UserControl
{
    // Below this width three cards side by side would cut their text.
    private const double ThreeCardsWidth = 480;

    public OverviewView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true && DataContext is OverviewViewModel overview)
            {
                overview.OnShown();
            }
        };
    }

    private void OnCardsSizeChanged(object sender, SizeChangedEventArgs e) =>
        Cards.Columns = e.NewSize.Width >= ThreeCardsWidth ? 3 : 1;
}
