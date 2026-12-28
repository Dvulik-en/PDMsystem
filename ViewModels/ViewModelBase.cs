using CommunityToolkit.Mvvm.ComponentModel;

namespace BKMsystem.ViewModels;

public abstract class ViewModelBase : ObservableObject
{
    public bool IsActiveTab { get; set; } = true;

    public virtual void OnTabActivated() { }

    public virtual void OnTabDeactivated() { }
}
