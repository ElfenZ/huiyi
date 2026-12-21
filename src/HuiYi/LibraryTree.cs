using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;

namespace HuiYi.App;

public abstract class LibraryNode : INotifyPropertyChanged
{
    private bool expanded = true;
    private bool selected;
    public abstract bool IsGroup { get; }
    public bool IsExpanded
    {
        get => expanded;
        set
        {
            if (expanded == value) return;
            expanded = value;
            PropertyChanged?.Invoke(this, new(nameof(IsExpanded)));
        }
    }
    public bool IsSelected
    {
        get => selected;
        set
        {
            if (selected == value) return;
            selected = value;
            PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise(string name) => PropertyChanged?.Invoke(this, new(name));
}

public sealed class SessionRow(string id, string title, string meta) : LibraryNode
{
    public override bool IsGroup => false;
    public string Id { get; } = id;
    private string title = title, meta = meta;
    private bool isChecked;
    private bool isMultiSelected, isBatchSelecting;
    private Visibility checkVisibility = Visibility.Collapsed;
    /// Changed in place while a meeting runs (its line count, its title from the notes), so the
    /// list isn't rebuilt for every line.
    public string Title { get => title; set { if (title == value) return; title = value; Raise(nameof(Title)); } }
    public string Meta { get => meta; set { if (meta == value) return; meta = value; Raise(nameof(Meta)); } }
    private bool archived;
    public bool Archived { get => archived; set { if (archived == value) return; archived = value; Raise(nameof(Archived)); } }
    public bool IsChecked { get => isChecked; set { if (isChecked == value) return; isChecked = value; Raise(nameof(IsChecked)); } }
    public bool IsBatchSelecting { get => isBatchSelecting; set { if (isBatchSelecting == value) return; isBatchSelecting = value; Raise(nameof(IsBatchSelecting)); } }
    public bool IsMultiSelected { get => isMultiSelected; set { if (isMultiSelected == value) return; isMultiSelected = value; Raise(nameof(IsMultiSelected)); } }
    public Visibility CheckVisibility { get => checkVisibility; set { if (checkVisibility == value) return; checkVisibility = value; Raise(nameof(CheckVisibility)); } }
}

public sealed class SessionGroupNode : LibraryNode
{
    public SessionGroupNode(string id, string title, IReadOnlyList<SessionRow> children)
    {
        Id = id;
        Title = title;
        Children = new ObservableCollection<SessionRow>(children);
        // Archiving or moving a meeting adds or removes one row here instead of rebuilding the tree.
        Children.CollectionChanged += (_, _) => Raise(nameof(Count));
    }

    public override bool IsGroup => true;
    public string Id { get; }
    public string Title { get; }
    public ObservableCollection<SessionRow> Children { get; }
    public int Count => Children.Count;
    public string? ExportFolder { get; init; }
    public Visibility ExportBadge => ExportFolder == null ? Visibility.Collapsed : Visibility.Visible;
}
