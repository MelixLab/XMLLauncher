using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace LinxLauncher.Views;

public sealed partial class PlayHistoryPage
{
    private static readonly string[] Weekdays = ["一", "二", "三", "四", "五", "六", "日"];
    private DateOnly _calendarStart, _calendarEnd;
    private DateOnly? _inspectDay;
    private int _weeksPerBand;
    private bool _settingDate;
    private readonly Dictionary<DateOnly, Grid> _cells = [];
    private Border? _selectionRing;

    private void ShowDashboard(PlayHistoryPreview preview)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var scope = preview.Scope;
        _calendarEnd = scope.Through is { } cutoff && cutoff < today ? cutoff : today;
        _calendarStart = _calendarEnd.AddYears(-1).AddDays(1);
        if (scope.From is { } from && from > _calendarStart) _calendarStart = from;
        Dashboard.Visibility = Visibility.Visible;
        ShowWeek(preview, today);
        ShowRecent(preview);

        var inYear = preview.Daily.Where(p => p.Key >= _calendarStart && p.Key <= _calendarEnd).ToArray();
        CalendarSummary.Text = $"{PlayHistoryService.Elapsed(TimeSpan.FromTicks(inYear.Sum(p => p.Value.Ticks)))} · {inYear.Length} 个活跃日";
        bool hasDates = _calendarStart <= _calendarEnd;
        CalendarRange.Text = hasDates ? $"{_calendarStart:yyyy.MM.dd} – {_calendarEnd:yyyy.MM.dd}" : "所选日期尚未到来";
        InspectDate.IsEnabled = hasDates;
        _settingDate = true;
        try
        {
            if (!hasDates) { _inspectDay = null; InspectDate.Date = null; }
            else
            {
                if (_inspectDay is not { } selected || selected < _calendarStart || selected > _calendarEnd)
                    _inspectDay = _calendarEnd;
                // Expand the old limits before applying the new range (a filter can move it by years).
                if (PickerDate(_calendarEnd) > InspectDate.MaxDate) InspectDate.MaxDate = PickerDate(_calendarEnd);
                InspectDate.MinDate = PickerDate(_calendarStart);
                InspectDate.MaxDate = PickerDate(_calendarEnd);
                InspectDate.Date = PickerDate(_inspectDay.Value);
            }
        }
        finally { _settingDate = false; }
        if (Legend.Children.Count == 0) BuildLegend();
        RenderCalendar(CalendarBands.ActualWidth);
    }

    private static DateTimeOffset PickerDate(DateOnly day) => new(day.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Local));
    private static int WeekdayIndex(DateOnly day) => ((int)day.DayOfWeek + 6) % 7;
    private static string DayText(DateOnly day, TimeSpan time) => $"{day:yyyy-MM-dd} 星期{Weekdays[WeekdayIndex(day)]} · {PlayHistoryService.Elapsed(time)}";

    private void Highlights_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool wide = e.NewSize.Width >= 690;
        Highlights.ColumnDefinitions[1].Width = wide ? new GridLength(0.8, GridUnitType.Star) : GridLength.Auto;
        Grid.SetColumn(RecentCard, wide ? 1 : 0);
        Grid.SetRow(RecentCard, wide ? 0 : 1);
        RecentCard.Margin = wide ? new Thickness(12, 0, 0, 0) : new Thickness(0, 12, 0, 0);
    }

    private void ShowWeek(PlayHistoryPreview preview, DateOnly today)
    {
        var monday = _calendarEnd.AddDays(-WeekdayIndex(_calendarEnd));
        var days = Enumerable.Range(0, 7).Select(monday.AddDays).ToArray();
        var amounts = days.Select(d => d <= _calendarEnd ? preview.Daily.GetValueOrDefault(d) : TimeSpan.Zero).ToArray();
        WeekTitle.Text = _calendarEnd == today ? "本周游玩" : "所选日期当周";
        WeekDates.Text = $"{monday:M.d} – {days[^1]:M.d}";
        WeekTotal.Text = PlayHistoryService.Elapsed(TimeSpan.FromTicks(amounts.Sum(a => a.Ticks)));
        TodayTotal.Text = preview.Scope.Includes(today) ? PlayHistoryService.Elapsed(preview.Daily.GetValueOrDefault(today)) : "范围外";
        int streak = 0;
        for (var d = _calendarEnd; preview.Daily.ContainsKey(d); d = d.AddDays(-1)) streak++;
        Streak.Text = $"{streak} 天";
        ToolTipService.SetToolTip(Streak, $"截至 {_calendarEnd:yyyy-MM-dd}，所选范围内连续有记录的天数");
        WeekBars.Children.Clear();
        if (WeekBars.ColumnDefinitions.Count == 0)
            foreach (var _ in days) WeekBars.ColumnDefinitions.Add(new ColumnDefinition());
        double peak = amounts.Max().TotalSeconds;
        for (int i = 0; i < days.Length; i++)
        {
            var day = days[i];
            bool available = preview.Scope.Includes(day) && day <= today;
            var stack = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Stretch };
            var track = new Grid { Height = 38, MaxWidth = 28, HorizontalAlignment = HorizontalAlignment.Stretch };
            track.Children.Add(new Border { Style = (Style)Resources["ChartRest"], Opacity = available ? 0.8 : 0.28 });
            if (amounts[i] > TimeSpan.Zero)
                track.Children.Add(new Border { Style = (Style)Resources["ChartFill"], Height = Math.Max(2, 38 * amounts[i].TotalSeconds / peak), VerticalAlignment = VerticalAlignment.Bottom });
            stack.Children.Add(track);
            stack.Children.Add(Label(Weekdays[i], HorizontalAlignment.Center));
            string text = available ? DayText(day, amounts[i]) : $"{day:yyyy-MM-dd} · {(day > today ? "尚未到来" : "筛选范围外")}";
            AutomationProperties.SetName(stack, text);
            ToolTipService.SetToolTip(stack, text);
            if (available) stack.Tapped += (_, _) => SelectDay(day);
            Grid.SetColumn(stack, i);
            WeekBars.Children.Add(stack);
        }
    }

    private void ShowRecent(PlayHistoryPreview preview)
    {
        RecentInstances.Children.Clear();
        var lastPlayed = preview.Rows.Where(row => row.Record.Target != null)
            .Select(row => (row.Record, Last: row.Slices.Where(s => s.Day.HasValue && s.Day <= _calendarEnd).MaxBy(s => s.End)))
            .Where(item => item.Last != null).OrderByDescending(item => item.Last!.End)
            .DistinctBy(item => item.Record.Target!.InstanceId).Take(3);
        foreach (var (record, last) in lastPlayed)
        {
            var name = record.Target!.DisplayName;
            var title = new TextBlock { Text = name, Style = (Style)Application.Current.Resources["BodyStrongTextStyle"], TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
            var date = Label(last!.Day!.Value.ToString("yy.MM.dd"), HorizontalAlignment.Right);
            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(date, 1); grid.Children.Add(title); grid.Children.Add(date);
            var button = new Button { Content = grid, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(button, $"{name} · {last.Day:yyyy-MM-dd} · 查看本次会话");
            ToolTipService.SetToolTip(button, $"{name} · {record.Identity?.Name ?? "未知角色"} · 查看本次会话");
            button.Click += (_, _) => { _selected = record.SessionId; GameSession.ShowDetails(record.SessionId); };
            RecentInstances.Children.Add(button);
        }
        if (RecentInstances.Children.Count == 0) RecentInstances.Children.Add(Label("所选范围暂无已游玩的实例", HorizontalAlignment.Left));
    }

    private TextBlock Label(string text, HorizontalAlignment alignment) => new()
    {
        Text = text, Style = (Style)Application.Current.Resources["CaptionTextStyle"], HorizontalAlignment = alignment,
        VerticalAlignment = VerticalAlignment.Center
    };

    private static int Intensity(TimeSpan duration) => duration == TimeSpan.Zero ? 0 : duration.TotalMinutes switch
    {
        < 30 => 1, < 60 => 2, < 120 => 3, _ => 4
    };
    private Border Swatch(int level) => new()
    {
        Style = (Style)Resources[level == 0 ? "ChartRest" : "ChartFill"], Opacity = level switch { 1 => 0.32, 2 => 0.55, 3 => 0.78, _ => 1 }
    };
    private void BuildLegend()
    {
        Legend.Children.Add(Label("少", HorizontalAlignment.Left));
        foreach (var level in Enumerable.Range(0, 5))
        {
            var swatch = Swatch(level); swatch.Width = swatch.Height = 12;
            Legend.Children.Add(swatch);
        }
        Legend.Children.Add(Label("多", HorizontalAlignment.Left));
        const string levels = "无记录、少于 30 分钟、30 至 59 分钟、1 至 2 小时以内、2 小时及以上";
        ToolTipService.SetToolTip(Legend, levels);
        AutomationProperties.SetName(Legend, levels);
    }

    private int WeeksPerBand(double width)
    {
        var firstMonday = _calendarStart.AddDays(-WeekdayIndex(_calendarStart));
        int weeks = Math.Max(1, (_calendarEnd.DayNumber - firstMonday.DayNumber) / 7 + 1);
        int capacity = Math.Max(1, (int)((width - 30) / 14));
        int bands = (int)Math.Ceiling((double)weeks / capacity);
        return (int)Math.Ceiling((double)weeks / bands);
    }
    private void CalendarBands_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_preview is { Rows.Count: > 0 } && e.NewSize.Width > 0 && WeeksPerBand(e.NewSize.Width) != _weeksPerBand)
            RenderCalendar(e.NewSize.Width);
    }
    private void RenderCalendar(double width)
    {
        CalendarBands.Children.Clear(); _cells.Clear(); _selectionRing = null;
        _weeksPerBand = width > 0 ? WeeksPerBand(width) : 53;
        var firstMonday = _calendarStart.AddDays(-WeekdayIndex(_calendarStart));
        for (var monday = firstMonday; _calendarStart <= _calendarEnd && monday <= _calendarEnd; monday = monday.AddDays(7 * _weeksPerBand))
        {
            var band = new Grid { ColumnSpacing = 2, RowSpacing = 2, HorizontalAlignment = HorizontalAlignment.Stretch };
            band.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
            for (int i = 0; i < _weeksPerBand; i++)
                band.ColumnDefinitions.Add(new ColumnDefinition { MaxWidth = 32 });
            band.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int r = 0; r < 7; r++)
            {
                band.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                if (r % 2 == 0) AddAt(band, Label(Weekdays[r], HorizontalAlignment.Left), r + 1, 0);
            }
            var last = monday.AddDays(7 * _weeksPerBand - 1);
            if (last > _calendarEnd) last = _calendarEnd;
            var start = monday > _calendarStart ? monday : _calendarStart;
            var labels = new List<(int Column, DateOnly Day)>();
            for (var day = start; day <= last; day = day.AddDays(1))
            {
                int col = (day.DayNumber - monday.DayNumber) / 7 + 1;
                if (day == start || day.Day == 1)
                {
                    if (labels.Count > 0 && col - labels[^1].Column < 3) labels.RemoveAt(labels.Count - 1);
                    if (labels.Count == 0 || col + 1 <= _weeksPerBand) labels.Add((col, day));
                }
                var amount = _preview!.Daily.GetValueOrDefault(day);
                var cell = new Grid { MinHeight = 15, Tag = day.DayNumber };
                cell.Children.Add(Swatch(Intensity(amount)));
                ToolTipService.SetToolTip(cell, DayText(day, amount));
                cell.Tapped += CalendarCell_Tapped;
                _cells.Add(day, cell);
                AddAt(band, cell, WeekdayIndex(day) + 1, col);
            }
            foreach (var (column, day) in labels)
            {
                var month = Label($"{day.Month}月", HorizontalAlignment.Left);
                month.TextWrapping = TextWrapping.NoWrap;
                Grid.SetColumnSpan(month, Math.Min(3, _weeksPerBand - column + 1));
                AddAt(band, month, 0, column);
            }
            CalendarBands.Children.Add(band);
        }
        UpdateDayDetail();
    }
    private static void AddAt(Grid grid, FrameworkElement element, int row, int column)
    {
        Grid.SetRow(element, row); Grid.SetColumn(element, column); grid.Children.Add(element);
    }
    private void CalendarCell_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (sender is Grid { Tag: int day }) SelectDay(DateOnly.FromDayNumber(day));
    }
    private void SelectDay(DateOnly day)
    {
        if (day < _calendarStart || day > _calendarEnd) return;
        _inspectDay = day;
        InspectDate.Date = PickerDate(day);
        UpdateDayDetail();
    }
    private void InspectDate_Changed(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (_settingDate) return;
        _inspectDay = args.NewDate is { } date ? DateOnly.FromDateTime(date.DateTime) : null;
        UpdateDayDetail();
    }
    private void UpdateDayDetail()
    {
        if (_selectionRing?.Parent is Grid old) old.Children.Remove(_selectionRing);
        if (_inspectDay is not { } day || !_cells.TryGetValue(day, out var cell) || _preview == null)
        {
            DayDetail.Text = ""; return;
        }
        _selectionRing ??= new Border { Style = (Style)Resources["ChartSelection"], IsHitTestVisible = false };
        cell.Children.Add(_selectionRing);
        DayDetail.Text = $"星期{Weekdays[WeekdayIndex(day)]} · {PlayHistoryService.Elapsed(_preview.Daily.GetValueOrDefault(day))}";
    }
}
