using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace TodoList;

public partial class MainWindow : Window
{
    private const string StartupValueName = "Ticky";
    private const string LegacyStartupValueName = "TodoListLight";
    private const string DefaultFontFamilyName = "Hancom MalangMalang, Han Santteut Dotum, Noto Sans KR, Malgun Gothic, Segoe UI";
    private static readonly string[] PreferredFontFamilies =
    [
        "Hancom MalangMalang",
        "Han Santteut Dotum",
        "Noto Sans KR",
        "Malgun Gothic",
        "Segoe UI",
        "Arial",
        "Verdana",
        "Tahoma"
    ];
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNotTopmost = new(-2);
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;

    private const string DefaultProjectName = StateStore.DefaultProjectName;

    private readonly ObservableCollection<TodoProject> _projects = [];
    private TodoProject _currentProject = new() { Name = DefaultProjectName };
    private TodoProject? _dropTargetProject;
    private TodoProject? _draggedProject;
    private Point _projectDragStartPoint;
    private bool _isDraggingProject;
    private bool _didReorderProject;
    private readonly DispatcherTimer _opacityCloseTimer;
    private Point _todoDragStartPoint;
    private TodoItem? _draggedTodoItem;
    private TodoItem? _selectionAnchor;
    private bool _clearSelectionOnMouseUp;
    private bool _isReorderingTodo;
    private bool _didReorderTodo;
    private bool _isShowingCurrentVersion;
    private UpdateCheckResult? _pendingUpdate;
    private bool _isInstallingUpdate;
    private AppState _state = new();
    private bool _isLoading = true;
    private string? _lastStateJson;
    private FileSystemWatcher? _stateWatcher;
    private DispatcherTimer? _externalChangeTimer;

    public MainWindow()
    {
        InitializeComponent();
        ProjectTabs.ItemsSource = _projects;
        _opacityCloseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _opacityCloseTimer.Tick += OpacityCloseTimer_Tick;

        LoadState();
        ApplyState();
        EnsureStartupEnabled();

        _isLoading = false;
        StartWatchingStateFile();
        _ = CheckForUpdatesOnStartupAsync();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyPinMode(save: false);
    }

    private void LoadState()
    {
        try
        {
            StateStore.WithLock(() =>
            {
                var json = StateStore.ReadText();
                _state = StateStore.Parse(json, out var changed);
                _lastStateJson = json;
                if (changed && json is not null)
                {
                    // Persist migrated data and new item ids so other readers (the MCP server) see stable ids.
                    _lastStateJson = StateStore.Serialize(_state);
                    StateStore.WriteText(_lastStateJson);
                }
            });
        }
        catch
        {
            _state = StateStore.Parse(null, out _);
        }
    }

    private void StartWatchingStateFile()
    {
        try
        {
            Directory.CreateDirectory(StateStore.DataDirectory);
            _externalChangeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _externalChangeTimer.Tick += (_, _) =>
            {
                _externalChangeTimer.Stop();
                ReloadIfChangedExternally();
            };

            _stateWatcher = new FileSystemWatcher(StateStore.DataDirectory, Path.GetFileName(StateStore.StatePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
            };
            FileSystemEventHandler onChange = (_, _) => Dispatcher.BeginInvoke(() =>
            {
                _externalChangeTimer.Stop();
                _externalChangeTimer.Start();
            });
            _stateWatcher.Changed += onChange;
            _stateWatcher.Created += onChange;
            _stateWatcher.Renamed += (sender, e) => onChange(sender, e);
            _stateWatcher.EnableRaisingEvents = true;
        }
        catch
        {
            Debug.WriteLine("Failed to watch the state file.");
        }
    }

    private void ReloadIfChangedExternally()
    {
        string? json;
        try
        {
            json = StateStore.WithLock(StateStore.ReadText);
        }
        catch
        {
            return;
        }

        if (json is not null && json != _lastStateJson)
        {
            ReloadFromJson(json);
        }
    }

    // Applies todo/project data written by another process (e.g. the MCP server); window settings stay as they are.
    private void ReloadFromJson(string json)
    {
        var state = StateStore.Parse(json, out _);
        var currentProjectId = _currentProject.Id;

        _isLoading = true;
        try
        {
            _didReorderProject = false;
            EndProjectDrag();
            EndTodoDrag();
            ClearSelection();

            foreach (var project in _projects)
            {
                foreach (var item in project.Items)
                {
                    item.PropertyChanged -= TodoItem_PropertyChanged;
                }
            }

            _projects.Clear();
            foreach (var project in state.Projects ?? [])
            {
                foreach (var item in project.Items)
                {
                    item.PropertyChanged += TodoItem_PropertyChanged;
                }

                _projects.Add(project);
            }

            SelectProject(_projects.FirstOrDefault(project => project.Id == currentProjectId) ?? _projects[0], save: false);
        }
        finally
        {
            _isLoading = false;
        }

        _lastStateJson = json;
    }

    private void ApplyState()
    {
        ApplyAppFont(_state.FontFamilyName, save: false);

        foreach (var project in _state.Projects ?? [])
        {
            foreach (var item in project.Items)
            {
                item.PropertyChanged += TodoItem_PropertyChanged;
            }

            _projects.Add(project);
        }

        SelectProject(
            _projects.FirstOrDefault(project => project.Id == _state.SelectedProjectId) ?? _projects[0],
            save: false);

        PinToggle.IsChecked = _state.IsPinned;
        ApplyPinMode(save: false);

        OpacitySlider.Value = _state.OpacityPercent;
        ApplyOpacity(_state.OpacityPercent);

        if (_state.Width >= MinWidth)
        {
            Width = _state.Width;
        }

        if (_state.Height >= MinHeight)
        {
            Height = _state.Height;
        }

        if (_state.Left is not null && _state.Top is not null && IsOnScreen(_state.Left.Value, _state.Top.Value, Width, Height))
        {
            Left = _state.Left.Value;
            Top = _state.Top.Value;
            WindowStartupLocation = WindowStartupLocation.Manual;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    private ObservableCollection<TodoItem> CurrentItems => _currentProject.Items;

    private void SelectProject(TodoProject project, bool save)
    {
        ClearSelection();
        foreach (var other in _projects)
        {
            other.IsSelected = ReferenceEquals(other, project);
        }

        _currentProject = project;
        TodoItems.ItemsSource = project.Items;

        if (save)
        {
            SaveState();
        }
    }

    private void ProjectTab_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TodoProject project)
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            RenameProject(project);
            e.Handled = true;
            return;
        }

        if (!ReferenceEquals(project, _currentProject))
        {
            SelectProject(project, save: true);
        }

        _draggedProject = project;
        _projectDragStartPoint = e.GetPosition(this);
        _isDraggingProject = false;
        _didReorderProject = false;
        e.Handled = true;
    }

    private void UpdateProjectDrag(MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _draggedProject is null)
        {
            return;
        }

        var position = e.GetPosition(this);
        if (!_isDraggingProject)
        {
            if (Math.Abs(position.X - _projectDragStartPoint.X) <= SystemParameters.MinimumHorizontalDragDistance)
            {
                return;
            }

            _isDraggingProject = true;
            Mouse.Capture(this, CaptureMode.SubTree);
        }

        e.Handled = true;

        var tab = FindProjectTab(VisualTreeHelper.HitTest(this, position)?.VisualHit);
        if (tab?.DataContext is not TodoProject target || ReferenceEquals(target, _draggedProject))
        {
            return;
        }

        var oldIndex = _projects.IndexOf(_draggedProject);
        var newIndex = _projects.IndexOf(target);
        if (oldIndex < 0 || newIndex < 0)
        {
            return;
        }

        // Only swap once the pointer passes the target's midpoint, so tabs of different widths don't flicker back and forth.
        var left = tab.TransformToAncestor(this).Transform(new Point(0, 0)).X;
        var center = left + tab.ActualWidth / 2;
        if ((newIndex > oldIndex && position.X < center) || (newIndex < oldIndex && position.X > center))
        {
            return;
        }

        _projects.Move(oldIndex, newIndex);
        _didReorderProject = true;
    }

    private void EndProjectDrag()
    {
        if (_isDraggingProject && _didReorderProject)
        {
            SaveState();
        }

        _draggedProject = null;
        _isDraggingProject = false;
        _didReorderProject = false;
    }

    private static Border? FindProjectTab(DependencyObject? child)
    {
        while (child is not null)
        {
            if (child is Border { Name: "TabRoot" } tab)
            {
                return tab;
            }

            child = VisualTreeHelper.GetParent(child);
        }

        return null;
    }

    private void ProjectTab_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TodoProject project)
        {
            return;
        }

        var menu = new ContextMenu();
        var renameItem = new MenuItem { Header = "\uC774\uB984\uBCC0\uACBD" };
        renameItem.Click += (_, _) => RenameProject(project);
        menu.Items.Add(renameItem);

        if (_projects.Count > 1)
        {
            if (_projects.IndexOf(project) > 0)
            {
                var moveLeftItem = new MenuItem { Header = "\uC67C\uCABD\uC73C\uB85C \uC774\uB3D9" };
                moveLeftItem.Click += (_, _) => MoveProject(project, -1);
                menu.Items.Add(moveLeftItem);
            }

            if (_projects.IndexOf(project) < _projects.Count - 1)
            {
                var moveRightItem = new MenuItem { Header = "\uC624\uB978\uCABD\uC73C\uB85C \uC774\uB3D9" };
                moveRightItem.Click += (_, _) => MoveProject(project, 1);
                menu.Items.Add(moveRightItem);
            }

            var deleteItem = new MenuItem { Header = "\uC0AD\uC81C" };
            deleteItem.Click += (_, _) => DeleteProject(project);
            menu.Items.Add(deleteItem);
        }

        menu.PlacementTarget = (UIElement)sender;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void ProjectTabsScroller_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        ProjectTabsScroller.ScrollToHorizontalOffset(ProjectTabsScroller.HorizontalOffset - e.Delta / 3.0);
        e.Handled = true;
    }

    private void AddProjectButton_Click(object sender, RoutedEventArgs e)
    {
        AddProject();
    }

    private void AddProjectButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        AddProject();
        e.Handled = true;
    }

    private void AddProject()
    {
        var name = ShowTextInputDialog("\uD504\uB85C\uC81D\uD2B8 \uCD94\uAC00", string.Empty)?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var project = new TodoProject { Name = name };
        _projects.Add(project);
        SelectProject(project, save: true);
        ProjectTabsScroller.ScrollToRightEnd();
    }

    private void RenameProject(TodoProject project)
    {
        var name = ShowTextInputDialog("\uD504\uB85C\uC81D\uD2B8 \uC774\uB984\uBCC0\uACBD", project.Name)?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        project.Name = name;
        SaveState();
    }

    private void MoveProject(TodoProject project, int offset)
    {
        var oldIndex = _projects.IndexOf(project);
        var newIndex = oldIndex + offset;
        if (oldIndex < 0 || newIndex < 0 || newIndex >= _projects.Count)
        {
            return;
        }

        _projects.Move(oldIndex, newIndex);
        SaveState();
    }

    private void DeleteProject(TodoProject project)
    {
        if (_projects.Count <= 1)
        {
            return;
        }

        if (project.Items.Count > 0)
        {
            var result = MessageBox.Show(
                this,
                $"'{project.Name}' \uD504\uB85C\uC81D\uD2B8\uC640 \uD56D\uBAA9 {project.Items.Count}\uAC1C\uB97C \uC0AD\uC81C\uD560\uAE4C\uC694?",
                "Ticky",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Question);
            if (result != MessageBoxResult.OK)
            {
                return;
            }
        }

        var index = _projects.IndexOf(project);
        foreach (var item in project.Items)
        {
            item.PropertyChanged -= TodoItem_PropertyChanged;
        }

        _projects.Remove(project);

        if (ReferenceEquals(project, _currentProject))
        {
            SelectProject(_projects[Math.Clamp(index, 0, _projects.Count - 1)], save: false);
        }

        SaveState();
    }

    private void MoveTodosToProject(IReadOnlyList<TodoItem> items, TodoProject target)
    {
        if (ReferenceEquals(target, _currentProject) || items.Count == 0)
        {
            return;
        }

        foreach (var item in items)
        {
            if (CurrentItems.Remove(item))
            {
                item.IsSelected = false;
                target.Items.Add(item);
            }
        }

        _selectionAnchor = null;
        SaveState();
    }

    private List<TodoItem> GetSelectedItems()
    {
        return CurrentItems.Where(item => item.IsSelected).ToList();
    }

    // The items an action on `item` applies to: the whole selection when `item` is part of it.
    private List<TodoItem> GetActionItems(TodoItem item)
    {
        if (item.IsSelected)
        {
            var selected = GetSelectedItems();
            if (selected.Count > 0)
            {
                return selected;
            }
        }

        return [item];
    }

    private void ClearSelection()
    {
        foreach (var item in CurrentItems)
        {
            item.IsSelected = false;
        }

        _selectionAnchor = null;
    }

    private void SelectRange(TodoItem from, TodoItem to)
    {
        var start = CurrentItems.IndexOf(from);
        var end = CurrentItems.IndexOf(to);
        if (start < 0 || end < 0)
        {
            return;
        }

        if (start > end)
        {
            (start, end) = (end, start);
        }

        for (var i = 0; i < CurrentItems.Count; i++)
        {
            CurrentItems[i].IsSelected = i >= start && i <= end;
        }
    }

    // Selects a separator plus everything below it up to the next separator; deselects if already all selected.
    private void ToggleSeparatorSection(TodoItem separator)
    {
        var start = CurrentItems.IndexOf(separator);
        if (start < 0)
        {
            return;
        }

        var end = start + 1;
        while (end < CurrentItems.Count && !CurrentItems[end].IsSeparator)
        {
            end++;
        }

        var section = CurrentItems.Skip(start).Take(end - start).ToList();
        var select = section.Any(item => !item.IsSelected);
        foreach (var item in section)
        {
            item.IsSelected = select;
        }
    }

    private void SelectAllItems()
    {
        foreach (var item in CurrentItems)
        {
            item.IsSelected = true;
        }

        _selectionAnchor = CurrentItems.FirstOrDefault();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            ClearSelection();
            e.Handled = true;
        }
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SelectAllItems();
            e.Handled = true;
        }
    }

    private void SetDropTargetProject(TodoProject? project)
    {
        if (ReferenceEquals(project, _currentProject))
        {
            project = null;
        }

        if (ReferenceEquals(project, _dropTargetProject))
        {
            return;
        }

        if (_dropTargetProject is not null)
        {
            _dropTargetProject.IsDropTarget = false;
        }

        _dropTargetProject = project;

        if (_dropTargetProject is not null)
        {
            _dropTargetProject.IsDropTarget = true;
        }
    }

    private void AddTodo()
    {
        var text = TodoInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var item = new TodoItem { Text = text };
        item.PropertyChanged += TodoItem_PropertyChanged;
        CurrentItems.Add(item);
        TodoInput.Clear();
        SaveState();
    }

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        AddTodo();
    }

    private void AddButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        AddTodo();
        e.Handled = true;
    }

    private void AddSeparatorMenuItem_Click(object sender, RoutedEventArgs e)
    {
        var targetItem = (sender as FrameworkElement)?.DataContext as TodoItem;
        var separator = new TodoItem { Kind = TodoItem.SeparatorKind };
        separator.PropertyChanged += TodoItem_PropertyChanged;

        var targetIndex = targetItem is null ? -1 : CurrentItems.IndexOf(targetItem);
        if (targetIndex < 0)
        {
            CurrentItems.Add(separator);
        }
        else
        {
            CurrentItems.Insert(targetIndex + 1, separator);
        }

        SaveState();
    }

    private void EditSeparatorMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TodoItem { IsSeparator: true } item)
        {
            return;
        }

        EditSeparatorTitle(item);
    }

    private void RenameTodoMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TodoItem item)
        {
            return;
        }

        RenameItem(item);
    }

    private void SeparatorRow_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        TodoItem_PreviewMouseRightButtonDown(sender, e);
    }

    private void EditSeparatorTitle(TodoItem item)
    {
        var title = ShowTextInputDialog("\uAD6C\uBD84\uC120 \uC774\uB984\uBCC0\uACBD", item.SeparatorTitle);
        if (title is null)
        {
            return;
        }

        item.SeparatorTitle = title.Trim();
        SaveState();
    }

    private void RenameItem(TodoItem item)
    {
        if (item.IsSeparator)
        {
            EditSeparatorTitle(item);
            return;
        }

        var text = ShowTextInputDialog("\uD56D\uBAA9 \uC774\uB984\uBCC0\uACBD", item.Text);
        if (text is null)
        {
            return;
        }

        item.Text = text.Trim();
        SaveState();
    }

    private void DeleteTodoButton_Click(object sender, RoutedEventArgs e)
    {
        DeleteItemFromElement(sender as FrameworkElement);
    }

    private void DeleteTodoButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        DeleteItemFromElement(sender as FrameworkElement);
        e.Handled = true;
    }

    private void DeleteItemFromElement(FrameworkElement? element)
    {
        if (element is null)
        {
            return;
        }

        var item = element.Tag as TodoItem ?? element.DataContext as TodoItem;
        if (item is null)
        {
            return;
        }

        item.PropertyChanged -= TodoItem_PropertyChanged;
        CurrentItems.Remove(item);
        SaveState();
    }

    private void TodoItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindParent<Button>(e.OriginalSource as DependencyObject) is not null ||
            FindParent<CheckBox>(e.OriginalSource as DependencyObject) is not null)
        {
            _draggedTodoItem = null;
            return;
        }

        if ((sender as FrameworkElement)?.DataContext is not TodoItem item)
        {
            return;
        }

        // Take focus off the input box so Ctrl+A / Esc act on the list.
        Keyboard.ClearFocus();
        _clearSelectionOnMouseUp = false;
        var modifiers = Keyboard.Modifiers;
        if (modifiers.HasFlag(ModifierKeys.Shift) && _selectionAnchor is not null && CurrentItems.Contains(_selectionAnchor))
        {
            SelectRange(_selectionAnchor, item);
        }
        else if (modifiers.HasFlag(ModifierKeys.Control) && item.IsSeparator)
        {
            ToggleSeparatorSection(item);
            _selectionAnchor = item;
        }
        else if (modifiers.HasFlag(ModifierKeys.Control))
        {
            item.IsSelected = !item.IsSelected;
            _selectionAnchor = item;
        }
        else if (item.IsSelected)
        {
            // Keep the selection so it can be dragged as a group; a plain click clears it on release.
            _clearSelectionOnMouseUp = true;
        }
        else
        {
            ClearSelection();
            _selectionAnchor = item;
        }

        _todoDragStartPoint = e.GetPosition(null);
        _draggedTodoItem = item;
        _isReorderingTodo = false;
        _didReorderTodo = false;
    }

    private void TodoItem_MouseMove(object sender, MouseEventArgs e)
    {
        UpdateTodoDrag(e);
    }

    private void TodoCheckBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TodoItem item)
        {
            return;
        }

        item.IsDone = !item.IsDone;
        e.Handled = true;
    }


    private void TodoItem_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TodoItem item)
        {
            return;
        }

        if (!item.IsSelected)
        {
            ClearSelection();
        }

        var menu = new ContextMenu { DataContext = item };
        var renameItem = new MenuItem { Header = "\uC774\uB984\uBCC0\uACBD", DataContext = item };
        renameItem.Click += RenameTodoMenuItem_Click;
        menu.Items.Add(renameItem);

        var addSeparatorItem = new MenuItem { Header = "\uAD6C\uBD84\uC120 \uCD94\uAC00", DataContext = item };
        addSeparatorItem.Click += AddSeparatorMenuItem_Click;
        menu.Items.Add(addSeparatorItem);

        var actionItems = GetActionItems(item);
        var countText = actionItems.Count > 1 ? $" ({actionItems.Count}\uAC1C)" : string.Empty;
        foreach (var project in _projects.Where(project => !ReferenceEquals(project, _currentProject)))
        {
            var target = project;
            var moveItem = new MenuItem { Header = $"\u2192 {target.Name}(\uC73C)\uB85C \uC774\uB3D9{countText}" };
            moveItem.Click += (_, _) => MoveTodosToProject(actionItems, target);
            menu.Items.Add(moveItem);
        }

        menu.PlacementTarget = (UIElement)sender;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void Window_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (IsMouseOver)
        {
            TopControls.Opacity = 1;
            TopControls.IsHitTestVisible = true;
            UpdateCurrentVersionBannerVisibility();
        }

        UpdateProjectDrag(e);
        UpdateTodoDrag(e);
    }

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        TopControls.Opacity = 1;
        TopControls.IsHitTestVisible = true;
        UpdateCurrentVersionBannerVisibility();
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        TopControls.Opacity = 0;
        TopControls.IsHitTestVisible = false;
        UpdateCurrentVersionBannerVisibility();

        if (OpacityPopup.IsOpen)
        {
            _opacityCloseTimer.Stop();
            _opacityCloseTimer.Start();
            return;
        }

        _opacityCloseTimer.Stop();
    }

    private void Window_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isReorderingTodo && _draggedTodoItem is not null && _dropTargetProject is not null)
        {
            MoveTodosToProject(GetActionItems(_draggedTodoItem), _dropTargetProject);
        }
        else if (_isReorderingTodo && _didReorderTodo)
        {
            SaveState();
        }
        else if (!_isReorderingTodo && _clearSelectionOnMouseUp && _draggedTodoItem is not null)
        {
            var clicked = _draggedTodoItem;
            ClearSelection();
            _selectionAnchor = clicked;
        }

        _clearSelectionOnMouseUp = false;

        EndProjectDrag();
        EndTodoDrag();
    }

    private void UpdateTodoDrag(MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _draggedTodoItem is null)
        {
            return;
        }

        var currentPosition = e.GetPosition(null);
        var movedEnough =
            Math.Abs(currentPosition.X - _todoDragStartPoint.X) > SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(currentPosition.Y - _todoDragStartPoint.Y) > SystemParameters.MinimumVerticalDragDistance;

        if (!movedEnough)
        {
            return;
        }

        if (!_isReorderingTodo)
        {
            BeginTodoDrag();
        }

        var windowPosition = e.GetPosition(this);
        UpdateDragGhost(windowPosition);
        ReorderTodoUnderPointer(windowPosition);
        e.Handled = true;
    }

    private void BeginTodoDrag()
    {
        _isReorderingTodo = true;
        var dragCount = _draggedTodoItem is null ? 0 : GetActionItems(_draggedTodoItem).Count;
        DragGhostText.Text = dragCount > 1
            ? $"{dragCount}\uAC1C \uD56D\uBAA9"
            : _draggedTodoItem?.DisplayText ?? string.Empty;
        DragGhost.Visibility = Visibility.Visible;
        Mouse.Capture(this, CaptureMode.SubTree);
    }

    private void UpdateDragGhost(Point position)
    {
        Canvas.SetLeft(DragGhost, Math.Clamp(position.X + 12, 8, Math.Max(8, ActualWidth - DragGhost.Width - 8)));
        Canvas.SetTop(DragGhost, Math.Clamp(position.Y + 10, 8, Math.Max(8, ActualHeight - 56)));
    }

    private void ReorderTodoUnderPointer(Point position)
    {
        var hit = VisualTreeHelper.HitTest(this, position);
        var targetProject = FindParentWithDataContext<TodoProject>(hit?.VisualHit);
        SetDropTargetProject(targetProject);
        if (targetProject is not null || (_draggedTodoItem is not null && GetActionItems(_draggedTodoItem).Count > 1))
        {
            // A multi-item drag only targets project tabs; reordering moves a single item.
            return;
        }

        var targetItem = FindParentWithDataContext<TodoItem>(hit?.VisualHit) ??
                         FindNearestItemByY(position);
        if (_draggedTodoItem is null ||
            targetItem is null ||
            ReferenceEquals(_draggedTodoItem, targetItem))
        {
            return;
        }

        var oldIndex = CurrentItems.IndexOf(_draggedTodoItem);
        var newIndex = CurrentItems.IndexOf(targetItem);
        if (oldIndex < 0 || newIndex < 0 || oldIndex == newIndex)
        {
            return;
        }

        CurrentItems.Move(oldIndex, newIndex);
        _didReorderTodo = true;
    }

    private TodoItem? FindNearestItemByY(Point position)
    {
        TodoItem? nearestItem = null;
        var nearestDistance = double.MaxValue;

        foreach (var item in CurrentItems)
        {
            if (TodoItems.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement container)
            {
                continue;
            }

            var topLeft = container.TransformToAncestor(this).Transform(new Point(0, 0));
            var top = topLeft.Y - 10;
            var bottom = topLeft.Y + Math.Max(container.ActualHeight, 32) + 10;
            if (position.Y >= top && position.Y <= bottom)
            {
                return item;
            }

            var center = (top + bottom) / 2;
            var distance = Math.Abs(position.Y - center);
            if (distance < nearestDistance)
            {
                nearestDistance = distance;
                nearestItem = item;
            }
        }

        return nearestDistance <= 28 ? nearestItem : null;
    }

    private void EndTodoDrag()
    {
        _draggedTodoItem = null;
        _isReorderingTodo = false;
        _didReorderTodo = false;
        SetDropTargetProject(null);
        DragGhost.Visibility = Visibility.Collapsed;
        Mouse.Capture(null);
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed ||
            FindParent<ButtonBase>(e.OriginalSource as DependencyObject) is not null)
        {
            return;
        }

        DragMove();
    }

    private void TopResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeFromTop(e.VerticalChange);
    }

    private void BottomResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeFromBottom(e.VerticalChange);
    }

    private void LeftResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeFromLeft(e.HorizontalChange);
    }

    private void RightResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeFromRight(e.HorizontalChange);
    }

    private void TopLeftResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeFromTop(e.VerticalChange);
        ResizeFromLeft(e.HorizontalChange);
    }

    private void TopRightResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeFromTop(e.VerticalChange);
        ResizeFromRight(e.HorizontalChange);
    }

    private void BottomLeftResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeFromBottom(e.VerticalChange);
        ResizeFromLeft(e.HorizontalChange);
    }

    private void BottomRightResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        ResizeFromBottom(e.VerticalChange);
        ResizeFromRight(e.HorizontalChange);
    }

    private void ResizeFromTop(double delta)
    {
        var newHeight = Height - delta;
        if (newHeight < MinHeight)
        {
            delta = Height - MinHeight;
            newHeight = MinHeight;
        }

        Top += delta;
        Height = newHeight;
        SaveState();
    }

    private void ResizeFromBottom(double delta)
    {
        Height = Math.Max(MinHeight, Height + delta);
        SaveState();
    }

    private void ResizeFromLeft(double delta)
    {
        var newWidth = Width - delta;
        if (newWidth < MinWidth)
        {
            delta = Width - MinWidth;
            newWidth = MinWidth;
        }

        Left += delta;
        Width = newWidth;
        SaveState();
    }

    private void ResizeFromRight(double delta)
    {
        Width = Math.Max(MinWidth, Width + delta);
        SaveState();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MinimizeButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        WindowState = WindowState.Minimized;
        e.Handled = true;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void CloseButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        Close();
        e.Handled = true;
    }

    private async Task CheckForUpdatesOnStartupAsync()
    {
        try
        {
            var result = await UpdateService.CheckLatestAsync();
            if (!result.HasUpdate)
            {
                ShowCurrentVersion(result.CurrentVersion);
                return;
            }

            _pendingUpdate = result;
            ShowUpdateAvailable();
            UpdateBannerText.Text = "업데이트 확인됨";
            UpdateBanner.Visibility = Visibility.Visible;
        }
        catch
        {
            // Startup update checks should never block the todo app.
        }
    }

    private void ShowCurrentVersion(string version)
    {
        _isShowingCurrentVersion = true;
        _pendingUpdate = null;
        _isInstallingUpdate = false;
        UpdateBannerDot.Fill = (Brush)FindResource("Line");
        UpdateBannerText.Text = $"v{version}";
        UpdateProgressBar.Visibility = Visibility.Collapsed;
        UpdateBanner.Cursor = Cursors.Arrow;
        UpdateBanner.IsHitTestVisible = false;
        UpdateCurrentVersionBannerVisibility();
    }

    private void ShowUpdateAvailable()
    {
        _isShowingCurrentVersion = false;
        _isInstallingUpdate = false;
        UpdateBannerDot.Fill = new SolidColorBrush(Color.FromRgb(49, 196, 141));
        UpdateProgressBar.Visibility = Visibility.Collapsed;
        UpdateBanner.Cursor = Cursors.Hand;
        UpdateBanner.IsHitTestVisible = true;
        UpdateBanner.Visibility = Visibility.Visible;
    }

    private void UpdateCurrentVersionBannerVisibility()
    {
        if (!_isShowingCurrentVersion)
        {
            return;
        }

        UpdateBanner.Visibility = IsMouseOver ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void UpdateBanner_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_pendingUpdate is null || _isInstallingUpdate)
        {
            return;
        }

        _isInstallingUpdate = true;
        ShowUpdateProgress(new UpdateProgress("업데이트 설치 중", 0));
        UpdateBanner.IsHitTestVisible = false;

        try
        {
            var progress = new Progress<UpdateProgress>(ShowUpdateProgress);
            var result = await UpdateService.InstallAsync(_pendingUpdate, progress);
#if DEBUG
            if (Environment.GetEnvironmentVariable("TICKY_UPDATE_TEST_ZIP") is not null)
            {
                await Task.Delay(700);
                ShowCurrentVersion(result.LatestVersion ?? result.CurrentVersion);
                _isInstallingUpdate = false;
            }
#endif
        }
        catch (Exception ex)
        {
            _isInstallingUpdate = false;
            UpdateBannerText.Text = "업데이트 실패";
            UpdateProgressBar.Visibility = Visibility.Collapsed;
            UpdateBanner.IsHitTestVisible = true;
            MessageBox.Show(
                this,
                $"업데이트 중 오류가 발생했습니다.\n{ex.Message}",
                "Ticky Update",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void ShowUpdateProgress(UpdateProgress progress)
    {
        UpdateBanner.Visibility = Visibility.Visible;
        UpdateProgressBar.Visibility = Visibility.Visible;

        if (progress.Percent is double percent)
        {
            UpdateProgressBar.IsIndeterminate = false;
            UpdateProgressBar.Value = Math.Clamp(percent, 0, 100);
            UpdateBannerText.Text = $"{progress.Status} {UpdateProgressBar.Value:0}%";
            return;
        }

        UpdateProgressBar.IsIndeterminate = true;
        UpdateBannerText.Text = progress.Status;
    }

    private void OpacityButton_MouseEnter(object sender, MouseEventArgs e)
    {
        _opacityCloseTimer.Stop();
        OpacityPopup.IsOpen = true;
    }

    private void OpacityButton_MouseLeave(object sender, MouseEventArgs e)
    {
        _opacityCloseTimer.Stop();
        _opacityCloseTimer.Start();
    }

    private void OpacityHoverArea_MouseEnter(object sender, MouseEventArgs e)
    {
        _opacityCloseTimer.Stop();
    }

    private void OpacityHoverArea_MouseLeave(object sender, MouseEventArgs e)
    {
        _opacityCloseTimer.Stop();
        _opacityCloseTimer.Start();
    }

    private void OpacityCloseTimer_Tick(object? sender, EventArgs e)
    {
        _opacityCloseTimer.Stop();

        if (OpacityButton.IsMouseOver || OpacityHoverArea.IsMouseOver || OpacitySlider.IsMouseOver)
        {
            _opacityCloseTimer.Start();
            return;
        }

        OpacityPopup.IsOpen = false;
    }

    private void TodoInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        AddTodo();
        e.Handled = true;
    }

    private void PinToggle_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        PinToggle.IsChecked = PinToggle.IsChecked != true;
        ApplyPinMode(save: true);
        e.Handled = true;
    }

    private void PinToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoading)
        {
            return;
        }

        ApplyPinMode(save: true);
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        ShowSettingsDialog();
    }

    private void SettingsButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        ShowSettingsDialog();
        e.Handled = true;
    }

    private void ApplyPinMode(bool save)
    {
        var isPinned = PinToggle.IsChecked == true;
        if (isPinned)
        {
            Topmost = false;
            Topmost = true;
            ApplyNativeTopmost(HwndTopmost);
        }
        else
        {
            Topmost = false;
            ApplyNativeTopmost(HwndNotTopmost);
        }

        if (save)
        {
            SaveState();
        }
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        ApplyOpacity(e.NewValue);

        if (!_isLoading)
        {
            SaveState();
        }
    }

    private void ApplyOpacity(double percent)
    {
        var value = Math.Clamp(percent, 45, 100);
        Opacity = value / 100;

        if (OpacityValue is not null)
        {
            OpacityValue.Text = $"{value:0}%";
        }
    }

    private void ApplyAppFont(string? fontFamilyName, bool save)
    {
        var selectedFontFamilyName = string.IsNullOrWhiteSpace(fontFamilyName)
            ? DefaultFontFamilyName
            : fontFamilyName.Trim();

        FontFamily = new FontFamily(selectedFontFamilyName);

        if (save)
        {
            SaveState();
        }
    }

    private void TodoItem_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TodoItem.IsSelected))
        {
            return;
        }

        if (!_isLoading)
        {
            SaveState();
        }
    }

    private void Window_StateChanged(object sender, EventArgs e)
    {
        if (!_isLoading)
        {
            SaveState();
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        SaveState();
    }

    private void SaveState()
    {
        _state = new AppState
        {
            Projects = [.. _projects],
            SelectedProjectId = _currentProject.Id,
            IsPinned = PinToggle.IsChecked == true,
            OpacityPercent = Math.Clamp(OpacitySlider.Value, 45, 100),
            FontFamilyName = FontFamily.Source,
            Left = GetFiniteOrNull(RestoreBounds.Left),
            Top = GetFiniteOrNull(RestoreBounds.Top),
            Width = GetFiniteOrDefault(RestoreBounds.Width, Width),
            Height = GetFiniteOrDefault(RestoreBounds.Height, Height)
        };

        var json = StateStore.Serialize(_state);
        string? externalJson = null;
        try
        {
            StateStore.WithLock(() =>
            {
                var current = StateStore.ReadText();
                if (current is not null && _lastStateJson is not null && current != _lastStateJson)
                {
                    // Another process changed the file since we last read or wrote it: take its data instead of overwriting it.
                    externalJson = current;
                    return;
                }

                if (current != json)
                {
                    StateStore.WriteText(json);
                }

                _lastStateJson = json;
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to save state: {ex.Message}");
            return;
        }

        if (externalJson is not null)
        {
            ReloadFromJson(externalJson);
        }
    }

    private static double? GetFiniteOrNull(double value)
    {
        return double.IsFinite(value) ? value : null;
    }

    private static double GetFiniteOrDefault(double value, double fallback)
    {
        return double.IsFinite(value) ? value : fallback;
    }

    private static bool IsOnScreen(double left, double top, double width, double height)
    {
        if (!double.IsFinite(left) || !double.IsFinite(top) || !double.IsFinite(width) || !double.IsFinite(height))
        {
            return false;
        }

        var right = left + width;
        var bottom = top + height;
        var screenLeft = SystemParameters.VirtualScreenLeft;
        var screenTop = SystemParameters.VirtualScreenTop;
        var screenRight = screenLeft + SystemParameters.VirtualScreenWidth;
        var screenBottom = screenTop + SystemParameters.VirtualScreenHeight;

        return right > screenLeft && left < screenRight && bottom > screenTop && top < screenBottom;
    }

    private static T? FindParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T typedParent)
            {
                return typedParent;
            }

            child = VisualTreeHelper.GetParent(child);
        }

        return null;
    }

    private static T? FindParentWithDataContext<T>(DependencyObject? child) where T : class
    {
        while (child is not null)
        {
            if (child is FrameworkElement { DataContext: T dataContext })
            {
                return dataContext;
            }

            child = VisualTreeHelper.GetParent(child);
        }

        return null;
    }

    private void ApplyNativeTopmost(IntPtr insertAfter)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
        {
            return;
        }

        SetWindowPos(handle, insertAfter, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    private void ShowSettingsDialog()
    {
        var dialog = new Window
        {
            Title = "\uC124\uC815",
            Width = 320,
            Height = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            FontFamily = FontFamily,
            Topmost = Topmost
        };

        var fontOptions = GetFontOptions();
        var currentFont = FontFamily.Source;

        var title = new TextBlock
        {
            Text = "\uC124\uC815",
            Foreground = (Brush)FindResource("Ink"),
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(16, 14, 16, 10)
        };

        var fontLabel = new TextBlock
        {
            Text = "\uD3F0\uD2B8",
            Foreground = (Brush)FindResource("Muted"),
            FontSize = 12,
            Margin = new Thickness(16, 0, 16, 6)
        };

        var fontComboBox = new ComboBox
        {
            ItemsSource = fontOptions,
            SelectedItem = fontOptions.FirstOrDefault(font => string.Equals(font, currentFont, StringComparison.OrdinalIgnoreCase))
                ?? fontOptions.FirstOrDefault(),
            Margin = new Thickness(16, 0, 16, 16),
            Style = (Style)FindResource(typeof(ComboBox)),
            ItemContainerStyle = (Style)FindResource(typeof(ComboBoxItem))
        };

        var okButton = new Button
        {
            Content = "\uD655\uC778",
            Style = (Style)FindResource("DialogButton"),
            Margin = new Thickness(0, 0, 8, 0)
        };

        var cancelButton = new Button
        {
            Content = "\uCDE8\uC18C",
            Style = (Style)FindResource("DialogButton")
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(16, 0, 16, 14)
        };
        buttons.Children.Add(okButton);
        buttons.Children.Add(cancelButton);

        var panel = new DockPanel();
        DockPanel.SetDock(title, Dock.Top);
        DockPanel.SetDock(fontLabel, Dock.Top);
        DockPanel.SetDock(fontComboBox, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(title);
        panel.Children.Add(fontLabel);
        panel.Children.Add(fontComboBox);
        panel.Children.Add(buttons);

        dialog.Content = new Border
        {
            Background = (Brush)FindResource("Paper"),
            BorderBrush = (Brush)FindResource("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = panel
        };

        okButton.Click += (_, _) =>
        {
            dialog.DialogResult = true;
            dialog.Close();
        };

        cancelButton.Click += (_, _) =>
        {
            dialog.DialogResult = false;
            dialog.Close();
        };

        if (dialog.ShowDialog() == true && fontComboBox.SelectedItem is string selectedFont)
        {
            ApplyAppFont(selectedFont, save: true);
        }
    }

    private static List<string> GetFontOptions()
    {
        var installedFontNames = Fonts.SystemFontFamilies
            .Select(font => font.Source)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var fonts = PreferredFontFamilies
            .Where(installedFontNames.Contains)
            .ToList();

        if (fonts.Count == 0)
        {
            fonts.Add("Malgun Gothic");
            fonts.Add("Segoe UI");
        }

        return fonts;
    }

    private string? ShowTextInputDialog(string titleText, string currentTitle)
    {
        var dialog = new Window
        {
            Title = titleText,
            Width = 260,
            Height = 130,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            FontFamily = FontFamily,
            Topmost = Topmost
        };

        var input = new TextBox
        {
            Text = currentTitle,
            Margin = new Thickness(14, 12, 14, 10),
            Height = 34,
            VerticalContentAlignment = VerticalAlignment.Center
        };

        var okButton = new Button
        {
            Content = "\uD655\uC778",
            Style = (Style)FindResource("DialogButton"),
            Margin = new Thickness(0, 0, 8, 0)
        };

        var cancelButton = new Button
        {
            Content = "\uCDE8\uC18C",
            Style = (Style)FindResource("DialogButton")
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(14, 0, 14, 12)
        };
        buttons.Children.Add(okButton);
        buttons.Children.Add(cancelButton);

        var panel = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        panel.Children.Add(input);

        dialog.Content = new Border
        {
            Background = (Brush)FindResource("Paper"),
            BorderBrush = (Brush)FindResource("Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = panel
        };

        okButton.Click += (_, _) =>
        {
            dialog.DialogResult = true;
            dialog.Close();
        };

        cancelButton.Click += (_, _) =>
        {
            dialog.DialogResult = false;
            dialog.Close();
        };

        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                dialog.DialogResult = true;
                dialog.Close();
                e.Handled = true;
            }
        };

        dialog.Loaded += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };

        return dialog.ShowDialog() == true ? input.Text : null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint flags);

    private static void EnsureStartupEnabled()
    {
        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run",
                writable: true);

            var processPath = Environment.ProcessPath;
            if (runKey is null || string.IsNullOrWhiteSpace(processPath))
            {
                return;
            }

            if (runKey.GetValue(LegacyStartupValueName) is not null)
            {
                runKey.DeleteValue(LegacyStartupValueName, throwOnMissingValue: false);
            }

            var existingValue = runKey.GetValue(StartupValueName) as string;
            var startupCommand = $"\"{processPath}\"";

            if (!string.Equals(existingValue, startupCommand, StringComparison.OrdinalIgnoreCase))
            {
                runKey.SetValue(StartupValueName, startupCommand);
            }
        }
        catch
        {
            Debug.WriteLine("Failed to register startup entry.");
        }
    }
}

public sealed class TodoItem : INotifyPropertyChanged
{
    public const string TodoKind = "Todo";
    public const string SeparatorKind = "Separator";

    private string _kind = TodoKind;
    private string _id = string.Empty;
    private string _text = string.Empty;
    private string _separatorTitle = string.Empty;
    private bool _isDone;
    private bool _isSelected;

    // Stable id used by the MCP server; empty until StateStore.Normalize assigns one.
    public string Id
    {
        get => _id;
        set => _id = value ?? string.Empty;
    }

    public string Kind
    {
        get => string.IsNullOrWhiteSpace(_kind) ? TodoKind : _kind;
        set
        {
            var normalizedValue = string.IsNullOrWhiteSpace(value) ? TodoKind : value;
            if (_kind == normalizedValue)
            {
                return;
            }

            _kind = normalizedValue;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsSeparator));
            OnPropertyChanged(nameof(DisplayText));
        }
    }

    public string Text
    {
        get => _text;
        set
        {
            if (_text == value)
            {
                return;
            }

            _text = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayText));
        }
    }

    public string SeparatorTitle
    {
        get => _separatorTitle;
        set
        {
            if (_separatorTitle == value)
            {
                return;
            }

            _separatorTitle = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DisplayText));
        }
    }

    public bool IsDone
    {
        get => _isDone;
        set
        {
            if (_isDone == value)
            {
                return;
            }

            _isDone = value;
            OnPropertyChanged();
        }
    }

    [JsonIgnore]
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            OnPropertyChanged();
        }
    }

    [JsonIgnore]
    public bool IsSeparator => string.Equals(Kind, SeparatorKind, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string DisplayText => IsSeparator
        ? string.IsNullOrWhiteSpace(SeparatorTitle) ? "구분선" : SeparatorTitle
        : Text;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

public sealed class TodoProject : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private bool _isSelected;
    private bool _isDropTarget;

    public string Id { get; set; } = StateStore.NewId();

    public string Name
    {
        get => _name;
        set
        {
            if (_name == value)
            {
                return;
            }

            _name = value;
            OnPropertyChanged();
        }
    }

    public ObservableCollection<TodoItem> Items { get; set; } = [];

    [JsonIgnore]
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            OnPropertyChanged();
        }
    }

    [JsonIgnore]
    public bool IsDropTarget
    {
        get => _isDropTarget;
        set
        {
            if (_isDropTarget == value)
            {
                return;
            }

            _isDropTarget = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

public sealed class AppState
{
    // Legacy single-list storage; read only to migrate older state files.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<TodoItem>? Items { get; set; }
    public List<TodoProject>? Projects { get; set; }
    public string? SelectedProjectId { get; set; }
    public bool IsPinned { get; set; } = true;
    public double OpacityPercent { get; set; } = 95;
    public string FontFamilyName { get; set; } = "Hancom MalangMalang, Han Santteut Dotum, Noto Sans KR, Malgun Gothic, Segoe UI";
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double Width { get; set; } = 360;
    public double Height { get; set; } = 520;
}
