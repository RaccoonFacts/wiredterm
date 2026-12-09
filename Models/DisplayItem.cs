using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace WiredTerm.Models;

public class DisplayItem : INotifyPropertyChanged
{
    private string _text = "";

    public string Role { get; init; } = "";   // user | assistant | system | image | error
    public BitmapImage? Image { get; init; }

    public string Text
    {
        get => _text;
        set { _text = value; OnPropertyChanged(); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
