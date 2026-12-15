using System.Windows;
using System.Windows.Input;
using Picer.App.ViewModels;
using Picer.Core.Gateway;

namespace Picer.App.Views;

public partial class ServiceBrowseWindow : Window
{
    internal ServiceBrowsePanel BrowsePanel { get; }
    public ServiceBrowseViewModel ViewModel => BrowsePanel.ViewModel;

    public ServiceBrowseWindow() : this(AppServices.Gateway, true) { }

    public ServiceBrowseWindow(IIndexGateway gateway, bool autoLoad)
    {
        InitializeComponent();
        BrowsePanel = new ServiceBrowsePanel(new ServiceBrowseViewModel(gateway, AppServices.GetClientServices()),
            autoLoad, readOnly: false);
        Content = BrowsePanel;
        Closed += (_, _) => ViewModel.CancelThumbnailWork();
    }

    internal bool HandleShortcut(Key key, ModifierKeys modifiers) => BrowsePanel.HandleShortcut(key, modifiers);
}
