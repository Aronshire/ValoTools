using System.ComponentModel;
using System.Runtime.CompilerServices;
using ValoTools.Services;

namespace ValoTools;

public sealed class Agent : INotifyPropertyChanged
{
    private bool _isSelected;
    private bool _isLoadoutAgentSelected;
    private bool _hasLoadoutPreset;
    private bool _isOwned = true;

    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Role { get; init; }
    public required string IconUrl { get; init; }
    public required string PortraitUrl { get; init; }
    public string? RoleIconUrl { get; init; }

    public string RoleDisplay => Loc.TranslateRole(Role);

    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
    }

    public bool IsLoadoutAgentSelected
    {
        get => _isLoadoutAgentSelected;
        set { if (_isLoadoutAgentSelected != value) { _isLoadoutAgentSelected = value; OnPropertyChanged(); } }
    }

    public bool HasLoadoutPreset
    {
        get => _hasLoadoutPreset;
        set { if (_hasLoadoutPreset != value) { _hasLoadoutPreset = value; OnPropertyChanged(); } }
    }

    public bool IsOwned
    {
        get => _isOwned;
        set { if (_isOwned != value) { _isOwned = value; OnPropertyChanged(); } }
    }

    public void RefreshLocalization() => OnPropertyChanged(nameof(RoleDisplay));

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
