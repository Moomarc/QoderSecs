using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using QoderSecs.App.Commands;
using QoderSecs.Core.Connection;
using QoderSecs.Core.Localization;
using QoderSecs.Core.Messages;

namespace QoderSecs.App.ViewModels;

/// <summary>
/// 通信记录集合、筛选视图和筛选命令。记录到达/移除与筛选计数在同处维护，
/// MainViewModel 只转发既有绑定属性并处理状态栏回调。
/// </summary>
internal sealed class RecordFilterCoordinator : ObservableObject
{
    private readonly Action<string> _announce;
    private readonly Action<string> _fail;
    private string _recordFilterText = string.Empty;
    private bool _recordFilterHasError;
    private int? _filterStream;
    private int? _filterFunction;
    private int _visibleRecordCount;

    public RecordFilterCoordinator(Action<string> announce, Action<string> fail)
    {
        _announce = announce;
        _fail = fail;
        RecordsView = new ListCollectionView(Records);
        ApplyRecordFilterCommand = new RelayCommand(
            Apply,
            () => RecordFilterText.Trim().Length > 0);
        ClearRecordFilterCommand = new RelayCommand(
            () => Clear(announce: true),
            () => IsRecordFilterActive);
    }

    public ObservableCollection<CommunicationRecord> Records { get; } = [];

    public ICollectionView RecordsView { get; }

    public RelayCommand ApplyRecordFilterCommand { get; }

    public RelayCommand ClearRecordFilterCommand { get; }

    public string RecordFilterText
    {
        get => _recordFilterText;
        set
        {
            if (SetProperty(ref _recordFilterText, value))
            {
                // 红框只标记刚才回车那一版写法不对，输入新内容时立即撤掉。
                RecordFilterHasError = false;
                ApplyRecordFilterCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool RecordFilterHasError
    {
        get => _recordFilterHasError;
        private set => SetProperty(ref _recordFilterHasError, value);
    }

    public bool IsRecordFilterActive => _filterStream is not null;

    public string ActiveRecordFilterText => _filterStream is { } stream
        ? _filterFunction is { } function ? $"S{stream}F{function}" : $"S{stream}"
        : string.Empty;

    public string RecordsHint => Records.Count == 0
        ? Loc.T("尚无通信记录", "No communication records yet", "통신 기록이 아직 없습니다")
        : IsRecordFilterActive && _visibleRecordCount == 0
            ? Loc.T($"没有 {ActiveRecordFilterText} 的记录", $"No records for {ActiveRecordFilterText}", $"{ActiveRecordFilterText} 기록이 없습니다")
            : string.Empty;

    public void Add(CommunicationRecord record)
    {
        Records.Add(record);
        if (Matches(record))
        {
            _visibleRecordCount++;
        }

        OnPropertyChanged(nameof(RecordsHint));
    }

    public void Remove(CommunicationRecord record)
    {
        Records.Remove(record);
        if (Matches(record))
        {
            _visibleRecordCount--;
        }

        OnPropertyChanged(nameof(RecordsHint));
    }

    public void ClearRecords()
    {
        Records.Clear();
        _visibleRecordCount = 0;
        OnPropertyChanged(nameof(RecordsHint));
    }

    public void Clear(bool announce)
    {
        var wasActive = IsRecordFilterActive;
        RecordFilterHasError = false;
        _filterStream = null;
        _filterFunction = null;
        RecordsView.Filter = null;
        RecordsView.Refresh();
        RecordFilterText = string.Empty;
        _visibleRecordCount = Records.Count;
        if (wasActive)
        {
            OnPropertyChanged(nameof(IsRecordFilterActive));
            OnPropertyChanged(nameof(ActiveRecordFilterText));
            OnPropertyChanged(nameof(RecordsHint));
        }

        ClearRecordFilterCommand.RaiseCanExecuteChanged();
        if (announce && wasActive)
        {
            _announce(Loc.T($"已取消筛选，恢复显示 {Records.Count} 条记录。", $"Filter cleared; showing all {Records.Count} records.", $"필터를 해제했습니다. 기록 {Records.Count}개를 모두 표시합니다."));
        }
    }

    private void Apply()
    {
        var text = RecordFilterText.Trim();
        if (!MessageLibrary.TryParseSignatureOrStream(text, out var stream, out var function))
        {
            RecordFilterHasError = true;
            _fail(Loc.T("筛选写法不对，例如 S6 或 S6F11。", "Invalid filter; try S6 or S6F11.", "필터 형식이 잘못되었습니다. 예: S6 또는 S6F11."));
            return;
        }

        RecordFilterHasError = false;
        _filterStream = stream;
        _filterFunction = function;
        RecordFilterText = function is { } f ? $"S{stream}F{f}" : $"S{stream}";
        RecordsView.Filter = item => item is CommunicationRecord record && Matches(record);
        RecordsView.Refresh();
        _visibleRecordCount = Records.Count(Matches);
        OnPropertyChanged(nameof(IsRecordFilterActive));
        OnPropertyChanged(nameof(ActiveRecordFilterText));
        OnPropertyChanged(nameof(RecordsHint));
        ClearRecordFilterCommand.RaiseCanExecuteChanged();
        _announce(_visibleRecordCount == 0
            ? Loc.T($"筛选已开启：只看 {ActiveRecordFilterText}，当前没有匹配记录（共 {Records.Count} 条）。", $"Filter on: {ActiveRecordFilterText} only, no matches ({Records.Count} total).", $"필터 켜짐: {ActiveRecordFilterText}만 표시, 일치 기록 없음(전체 {Records.Count}개).")
            : Loc.T($"筛选已开启：只看 {ActiveRecordFilterText}（共 {Records.Count} 条，显示 {_visibleRecordCount} 条）。", $"Filter on: {ActiveRecordFilterText} only ({Records.Count} total, showing {_visibleRecordCount}).", $"필터 켜짐: {ActiveRecordFilterText}만 표시(전체 {Records.Count}개 중 {_visibleRecordCount}개)."));
    }

    private bool Matches(CommunicationRecord record) =>
        _filterStream is not { } stream
        || (record.Header.Stream == stream
            && (_filterFunction is not { } function || record.Header.Function == function));
}
