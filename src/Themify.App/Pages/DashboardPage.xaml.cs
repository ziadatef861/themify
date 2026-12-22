using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Themify.App.Controls;
using Themify.App.Services;
using Themify.App.ViewModels;

namespace Themify.App.Pages;

public sealed partial class DashboardPage : Page
{
    public DashboardViewModel VM { get; } = new();

    public DashboardPage() => InitializeComponent();

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        ThemeState.Set(ViewState.Loading);
        try
        {
            await VM.LoadAsync();
            Preview.Theme = VM.Theme;
            ThemeState.Set(ViewState.Hidden);
        }
        catch (Exception ex)
        {
            Log.Error("Dashboard load failed", ex);
            ThemeState.Set(ViewState.Error, "Couldn't load the dashboard", ex.Message);
        }
    }
}
