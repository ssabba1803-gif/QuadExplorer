using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;

namespace QuadExplorer.ViewModels;

/// <summary>폴더 트리 노드. 하위 폴더는 펼칠 때 불러온다(지연 로딩).</summary>
public sealed class TreeNode : INotifyPropertyChanged
{
    private static readonly TreeNode DummyNode = new();

    private bool _isExpanded;
    private bool _isSelected;
    private string _name;

    private TreeNode()
    {
        _name = string.Empty;
        FullPath = string.Empty;
        IsDummy = true;
    }

    public TreeNode(string name, string fullPath, int depth, bool isDrive)
    {
        _name = name;
        FullPath = fullPath;
        Depth = depth;
        IsDrive = isDrive;
        Children.Add(DummyNode);
    }

    public string Name
    {
        get => _name;
        set
        {
            if (_name == value) return;
            _name = value;
            OnPropertyChanged(nameof(Name));
        }
    }

    public string FullPath { get; }
    public int Depth { get; }
    public bool IsDrive { get; }
    public bool IsDummy { get; }
    public bool IsLoaded { get; set; }
    public bool IsLoading { get; set; }
    public string Glyph => IsDrive ? "\uEDA2" : "\uE8B7";
    public Thickness Indent => new(Depth * 12 + 2, 0, 0, 0);
    public ObservableCollection<TreeNode> Children { get; } = new();

    public void ResetToUnloaded()
    {
        Children.Clear();
        Children.Add(DummyNode);
        IsLoaded = false;
    }

    public bool HasDummyChild => Children.Count == 1 && Children[0].IsDummy;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged(nameof(IsSelected));
        }
    }

    /// <summary>하위 폴더 로드 중인 작업(동시에 두 번 읽지 않도록).</summary>
    internal System.Threading.Tasks.Task? LoadTask { get; set; }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            OnPropertyChanged(nameof(IsExpanded));
            if (value) ExpandRequested?.Invoke(this);
        }
    }

    /// <summary>펼쳐질 때 하위 폴더 로드를 요청(트리 뷰가 처리).</summary>
    public static event Action<TreeNode>? ExpandRequested;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
