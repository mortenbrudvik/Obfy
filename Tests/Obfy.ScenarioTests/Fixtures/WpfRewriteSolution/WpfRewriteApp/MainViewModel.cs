using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace WpfRewriteApp;

public class MainViewModel : INotifyPropertyChanged
{
    private string _title = "InitialTitle";
    private int _count;

    public event PropertyChangedEventHandler? PropertyChanged;

    public MainViewModel()
    {
        IncrementCommand = new RelayCommand(() => Count++);
    }

    public string Title
    {
        get => _title;
        set
        {
            if (string.Equals(_title, value, StringComparison.Ordinal))
                return;
            _title = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Title"));
        }
    }

    public int Count
    {
        get => _count;
        set
        {
            if (_count == value)
                return;
            _count = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Summary));
        }
    }

    public string Summary => $"Count={_count}";

    public ICommand IncrementCommand { get; }

    public void Reset()
    {
        _title = "ResetTitle";
        OnPropertyChanged(nameof(Title));
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private sealed class RelayCommand(Action execute) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => execute();
    }
}
