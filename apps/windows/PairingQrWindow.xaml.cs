using System.Net;
using System.Windows;
using System.Windows.Controls;

namespace LanShelf.Windows;

public partial class PairingQrWindow : Window
{
    private readonly string fingerprint;

    public PairingQrWindow(IPAddress[] addresses, string fingerprint)
    {
        this.fingerprint = fingerprint;
        InitializeComponent();
        Address.ItemsSource = addresses;
        Address.SelectedIndex = 0;
    }

    private void ChangeAddress(object sender, SelectionChangedEventArgs e)
    {
        if (Address.SelectedItem is IPAddress address)
            Code.Source = PairingQr.Encode(new PairingInvite(address, fingerprint));
    }
}
