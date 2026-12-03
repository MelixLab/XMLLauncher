using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using LinxLauncher.Controls;
using LinxLauncher.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace LinxLauncher.Views;

/// <summary>
/// 账户页：卡包。
///
/// 当前账户展开，其余账户叠成信息条；高度由实际文字和操作区测量决定。
/// 切换时同步移动和展开，系统关闭动画或页面卸载时直接落到最终布局。
/// </summary>
public sealed partial class AccountsPage : Page
{
    private const double CardHeight = 140;
    private const double StripHeight = 80;
    private const double StripOverlap = 22;

    private static TimeSpan AnimDuration => TimeSpan.FromMilliseconds(240 * WindowAppearance.MotionAmount);

    private sealed class CardRefs
    {
        public required string AccountId { get; init; }
        public required Border Root { get; init; }

        // 展开态
        public required Grid Expanded { get; init; }
        public required TextBlock Name { get; init; }
        public required TextBlock Kind { get; init; }
        public required TextBlock Uuid { get; init; }
        public required TextBlock Skin { get; init; }
        public required Border KindBadge { get; init; }
        public required AdaptiveWrapPanel Actions { get; init; }
        public required Button SkinButton { get; init; }
        public required Button DefaultButton { get; init; }
        public required Button RefreshToken { get; init; }
        public required Image Avatar { get; init; }
        public required TextBlock Initial { get; init; }

        // 折叠态
        public required Grid Compact { get; init; }
        public required Button Selector { get; init; }
        public required TextBlock CompactName { get; init; }
        public required TextBlock CompactMeta { get; init; }
        public required Image CompactAvatar { get; init; }
        public required TextBlock CompactInitial { get; init; }
        public int AvatarVersion { get; set; }
    }

    private readonly Dictionary<string, CardRefs> _cards = new();
    private readonly List<string> _order = new();
    private readonly ViewTransition _viewTransition;
    private Storyboard? _deckAnimation;
    private SkinsPage? _skinPage;
    private string? _returnAccountId;
    private string? _viewedId;
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _cardAction;

    private void PageScroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Canvas 不将子卡片宽度计入 DesiredSize。明确指定滚动内容宽度，
        // 避免 MaxWidth + Stretch 下测量宽度与实际宽度不同而产生额外居中偏移。
        PageContent.Width = Math.Min(PageContent.MaxWidth, Math.Max(0, e.NewSize.Width));
    }

    private double DeckWidth => Math.Max(0,
        Math.Min(PageScroller.ActualWidth, PageContent.MaxWidth) - PageContent.Padding.Left - PageContent.Padding.Right);

    private void ViewNavigationHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double side = e.NewSize.Width < 720 ? 16 : 32;
        AccountHeader.Padding = new Thickness(side, e.NewSize.Width < 720 ? 20 : 28, side, 0);
        PageContent.Padding = new Thickness(side, 4, side, 24);
    }

    public AccountsPage()
    {
        InitializeComponent();
        _viewTransition = new ViewTransition(this, ViewNavigationHost, PageScroller, SkinView);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void DeckHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 卡片宽度由外层视口决定，不再将 Canvas 的布局结果写回子项宽度。
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) < .5) return;
        LayoutDeck(_order, animate: false);
    }

    private void PageHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < 720;
        Grid.SetColumn(HeaderActions, narrow ? 0 : 1);
        Grid.SetRow(HeaderActions, narrow ? 1 : 0);
        HeaderActions.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        PageHeader.ColumnSpacing = narrow ? 0 : 24;
        PageHeader.RowSpacing = narrow ? 16 : 0;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AccountStore.Instance.Changed -= OnStoreChanged;
        StopDeckAnimation();
        _lifetime ??= new();
        WardrobeService.DisplayChanged -= DisplayChanged;
        WardrobeService.DisplayChanged += DisplayChanged;
        AccountStore.Instance.Changed += OnStoreChanged;
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        AccountStore.Instance.Changed -= OnStoreChanged;
        WardrobeService.DisplayChanged -= DisplayChanged;
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        StopDeckAnimation();
    }

    private void DisplayChanged(string accountId) => DispatcherQueue.TryEnqueue(() =>
    {
        if (IsLoaded && _cards.TryGetValue(accountId, out var card) && AccountService.Store.FindById(accountId) is { } account)
            _ = UpdateAvatarsAsync(card, account);
    });

    private void OnStoreChanged() => DispatcherQueue.TryEnqueue(Refresh);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ShowAccounts(restoreFocus: false);
        Refresh();
        if (e.Parameter is string accountId) ShowSkin(accountId, animate: false);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _viewTransition.Stop();
        _skinPage?.StopPreview();
        StopDeckAnimation();
        base.OnNavigatedFrom(e);
    }

    internal void ShowSkin(string? accountId, bool animate = true)
    {
        _cardAction?.Cancel();
        if (_skinPage is null)
        {
            _skinPage = new SkinsPage();
            SkinView.Children.Add(_skinPage);
        }
        _returnAccountId = string.IsNullOrWhiteSpace(accountId) ? AccountService.Current?.Id : accountId;
        _skinPage.ShowAccount(_returnAccountId);
        StopDeckAnimation();
        AccountBreadcrumb.ParentTitle = "游戏账号";
        AccountBreadcrumb.CurrentTitle = "皮肤";
        if (animate)
            _viewTransition.Show(SkinView, forward: true, AccountBreadcrumb.FocusParent);
        else
            _viewTransition.Reset(SkinView);
    }

    internal void ShowAccounts(bool restoreFocus = true)
    {
        _skinPage?.StopPreview();
        AccountBreadcrumb.ParentTitle = string.Empty;
        AccountBreadcrumb.CurrentTitle = "游戏账号";
        if (restoreFocus)
            _viewTransition.Show(PageScroller, forward: false, RestoreAccountFocus);
        else
            _viewTransition.Reset(PageScroller);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => ShowAccounts();

    private void RestoreAccountFocus()
    {
        if (_returnAccountId is not null && _cards.TryGetValue(_returnAccountId, out var card))
            (card.Actions.Visibility == Visibility.Visible ? card.SkinButton : card.Selector).Focus(FocusState.Programmatic);
        else
            AddOfflineButton.Focus(FocusState.Programmatic);
    }

    // ================= 刷新 =================

    private void Refresh()
    {
        var accounts = AccountService.Store.Accounts.ToList();
        var current = AccountService.Current;

        if (!accounts.Any(a => a.Id == _viewedId))
        {
            _cardAction?.Cancel();
            _viewedId = current?.Id;
        }

        // 账户增删才重建卡片；单纯切换只做动画，卡片实例不动
        var needRebuild = accounts.Count != _cards.Count ||
                          accounts.Any(a => !_cards.ContainsKey(a.Id));

        if (needRebuild) BuildCards(accounts);

        foreach (var account in accounts)
        {
            if (_cards.TryGetValue(account.Id, out var refs))
                UpdateCard(refs, account, account.Id == current?.Id);
        }

        // 目标顺序：当前账户第一，其余保持原有相对顺序
        var target = new List<string>();
        if (_viewedId != null && _cards.ContainsKey(_viewedId)) target.Add(_viewedId);
        target.AddRange(_order.Where(id => id != _viewedId && _cards.ContainsKey(id)));

        var reordered = !_order.SequenceEqual(target);
        if (_deckAnimation is null || reordered || needRebuild)
            LayoutDeck(target, animate: !needRebuild && reordered);

        _order.Clear();
        _order.AddRange(target);

        CountText.Text = AccountService.Store.LoadError ?? (accounts.Count == 0 ? "添加游戏角色后即可启动游戏。" : $"{accounts.Count} 个游戏角色");

        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            FontService.Apply(this);
            if (_deckAnimation is null) LayoutDeck(_order, animate: false);
        });
    }

    private void BuildCards(List<GameAccount> accounts)
    {
        StopDeckAnimation();
        DeckHost.Children.Clear();
        _cards.Clear();
        _order.Clear();

        foreach (var account in accounts)
        {
            var refs = BuildCard(account);
            DeckHost.Children.Add(refs.Root);
            _cards[account.Id] = refs;
            _order.Add(account.Id);
        }
    }

    private void LayoutDeck(List<string> order, bool animate)
    {
        var previous = _cards.ToDictionary(pair => pair.Key,
            pair => (Top: Canvas.GetTop(pair.Value.Root), Height: pair.Value.Root.Height));
        StopDeckAnimation();
        animate = animate && IsLoaded && WindowAppearance.NavigateWithMotion;
        var storyboard = new Storyboard();
        double cursor = 0;
        double total = 0;

        for (var i = 0; i < order.Count; i++)
        {
            var refs = _cards[order[i]];
            var isCurrent = i == 0;
            var width = DeckWidth;
            refs.Root.Width = width;
            var narrow = width < 700;
            Grid.SetColumn(refs.Actions, narrow ? 0 : 2);
            Grid.SetColumnSpan(refs.Actions, narrow ? 3 : 1);
            Grid.SetRow(refs.Actions, narrow ? 1 : 0);

            // 展开/折叠两套内容
            refs.Expanded.Visibility = isCurrent ? Visibility.Visible : Visibility.Collapsed;
            refs.Compact.Visibility = isCurrent ? Visibility.Collapsed : Visibility.Visible;
            refs.Actions.Visibility = isCurrent ? Visibility.Visible : Visibility.Collapsed;
            var content = isCurrent ? refs.Expanded : refs.Compact;
            content.Measure(new Size(Math.Max(0, width - 3), double.PositiveInfinity));
            var height = Math.Max(isCurrent ? CardHeight : StripHeight, content.DesiredSize.Height + 3);

            Canvas.SetLeft(refs.Root, 0);
            Canvas.SetZIndex(refs.Root, 1000 - i);

            var (oldTop, oldHeight) = previous[order[i]];
            Canvas.SetTop(refs.Root, cursor);
            refs.Root.Height = height;
            if (animate)
                AnimateCard(storyboard, refs.Root, double.IsNaN(oldTop) ? cursor : oldTop, oldHeight, cursor, height);

            cursor += height;

            // 每张都和下一张重叠一段：看上去就是一摞卡
            if (i < order.Count - 1) cursor -= StripOverlap;

            total = cursor;
        }

        DeckHost.Height = Math.Max(CardHeight, total);
        if (storyboard.Children.Count > 0)
        {
            _deckAnimation = storyboard;
            storyboard.Completed += (_, _) =>
            {
                if (!ReferenceEquals(_deckAnimation, storyboard)) return;
                storyboard.Stop();
                _deckAnimation = null;
                LayoutDeck(_order, animate: false);
            };
            try { storyboard.Begin(); }
            catch (Exception ex)
            {
                StopDeckAnimation();
                Log.Warn("账户卡包动画失败：" + ex.Message);
            }
        }
    }

    private void StopDeckAnimation()
    {
        _deckAnimation?.Stop();
        _deckAnimation = null;
    }

    /// <summary>高度 + 位置的同步动画。位置用 Canvas.Top（会走布局，所以两张都要开 dependent animation）。</summary>
    private static void AnimateCard(Storyboard storyboard, Border card, double oldTop, double oldHeight, double top, double height)
    {
        try
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

            var move = new DoubleAnimation
            {
                From = oldTop,
                To = top,
                Duration = AnimDuration,
                EasingFunction = ease,
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(move, card);
            Storyboard.SetTargetProperty(move, "(Canvas.Top)");
            storyboard.Children.Add(move);

            var grow = new DoubleAnimation
            {
                From = oldHeight,
                To = height,
                Duration = AnimDuration,
                EasingFunction = ease,
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(grow, card);
            Storyboard.SetTargetProperty(grow, "Height");
            storyboard.Children.Add(grow);

        }
        catch (Exception ex)
        {
            Log.Warn("账户卡片动画失败：" + ex.Message);
            Canvas.SetTop(card, top);
            card.Height = height;
        }
    }

    // ================= 单张卡片 =================

    private CardRefs BuildCard(GameAccount account)
    {
        var secondary = ThemeService.Brush("SecondaryTextBrush");
        var primary = ThemeService.Brush("PrimaryTextBrush");

        // ---------- 展开态 ----------
        var initial = new TextBlock
        {
            Text = FirstLetter(account.Name),
            FontSize = 24,
            FontFamily = FontService.BodyFont,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = secondary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var avatar = new Image { Stretch = Stretch.Fill, Visibility = Visibility.Collapsed };

        var avatarHost = new Border
        {
            Width = 52,
            Height = 52,
            CornerRadius = new CornerRadius(6),
            Background = ThemeService.Brush("CardHoverBackgroundBrush"),
            VerticalAlignment = VerticalAlignment.Top,
            Child = new Grid { Children = { initial, avatar } }
        };
        CardAppearance.SetIsCard(avatarHost, true);

        var name = new TextBlock
        {
            Text = account.Name,
            FontSize = 19,
            FontFamily = FontService.BodyFont,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = primary,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var kindText = new TextBlock
        {
            Text = account.KindText,
            FontSize = 12,
            FontFamily = FontService.BodyFont,
            Foreground = ThemeService.Brush("LinkTextBrush"),
            VerticalAlignment = VerticalAlignment.Center
        };

        var kindBadge = new Border
        {
            Padding = new Thickness(7, 2, 7, 2),
            CornerRadius = new CornerRadius(3),
            Background = ThemeService.Brush("BrandSoftBrush"),
            Child = kindText
        };
        CardAppearance.SetIsCard(kindBadge, true);

        var uuid = new TextBlock
        {
            Text = FormatUuid(account.EffectiveUuid),
            FontSize = 11,
            FontFamily = new FontFamily("Consolas"),
            Foreground = secondary,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };

        var metaRow = new AdaptiveWrapPanel
        {
            Spacing = 8,
            Children = { kindBadge, uuid }
        };

        var skin = new TextBlock
        {
            Text = "",
            FontSize = 11,
            FontFamily = FontService.BodyFont,
            Foreground = secondary,
            TextWrapping = TextWrapping.Wrap
        };

        var texts = new StackPanel
        {
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Top,
            Children = { name, metaRow, skin }
        };

        var skinButton = SmallButton("皮肤");
        skinButton.Click += (_, _) => ShowSkin(account.Id);

        var refreshButton = SmallButton("续期");
        refreshButton.Click += async (_, _) => await RefreshTokenAsync(account.Id);
        refreshButton.Visibility = account.IsMicrosoft ? Visibility.Visible : Visibility.Collapsed;

        var removeButton = SmallButton("删除");
        removeButton.Click += async (_, _) => await RemoveAsync(account.Id);

        var setDefault = SmallButton("设为默认");
        setDefault.Click += (_, _) =>
        {
            try { AccountService.SetCurrent(account.Id); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MainWindow.Instance?.Toast("保存默认角色失败，请重试。", true); }
        };

        var actions = new AdaptiveWrapPanel
        {
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 10, 0, 0),
            Children = { setDefault, skinButton, refreshButton, removeButton }
        };

        if (!account.IsMicrosoft)
        {
            var rename = SmallButton("改名");
            rename.Click += async (_, _) => await RenameOfflineAsync(account.Id);
            actions.Children.Insert(1, rename);
        }

        var expandedRow = new Grid { ColumnSpacing = 18 };
        expandedRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        expandedRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        expandedRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        expandedRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        expandedRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        expandedRow.Children.Add(avatarHost);
        Grid.SetColumn(texts, 1);
        expandedRow.Children.Add(texts);
        Grid.SetColumn(actions, 2);
        expandedRow.Children.Add(actions);

        var expanded = new Grid
        {
            Padding = new Thickness(20, 14, 20, 14),
            Children = { expandedRow }
        };

        // ---------- 折叠态：一条 68 高的信息条 ----------
        var compactInitial = new TextBlock
        {
            Text = FirstLetter(account.Name),
            FontSize = 17,
            FontFamily = FontService.BodyFont,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = secondary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var compactAvatar = new Image { Stretch = Stretch.Fill, Visibility = Visibility.Collapsed };

        var compactAvatarHost = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(5),
            Background = ThemeService.Brush("CardHoverBackgroundBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Grid { Children = { compactInitial, compactAvatar } }
        };
        CardAppearance.SetIsCard(compactAvatarHost, true);

        var compactName = new TextBlock
        {
            Text = account.Name,
            FontSize = 15,
            FontFamily = FontService.BodyFont,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = primary,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var compactMeta = new TextBlock
        {
            Text = $"{account.KindText} · {account.ModelText}",
            FontSize = 10,
            FontFamily = FontService.BodyFont,
            Foreground = secondary,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var compactTexts = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { compactName, compactMeta }
        };

        var compactRow = new Grid { ColumnSpacing = 12 };
        compactRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        compactRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        compactRow.Children.Add(compactAvatarHost);
        Grid.SetColumn(compactTexts, 1);
        compactRow.Children.Add(compactTexts);

        var selector = new Button
        {
            // 顶部留出 26px：上面那张卡会盖住信息条的头 22px，内容要躲开
            Padding = new Thickness(18, 26, 18, 6),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(12),
            Content = compactRow
        };
        selector.Click += (_, _) => SelectAccount(account.Id);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(selector, $"查看游戏角色 {account.Name}");
        var compact = new Grid
        {
            Visibility = Visibility.Collapsed,
            Children = { selector }
        };

        // ---------- 卡片本体 ----------
        var root = new Border
        {
            Width = DeckWidth,
            Height = CardHeight,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            CornerRadius = new CornerRadius(12),
            Background = ThemeService.Brush("CardBackgroundBrush"),
            BorderBrush = ThemeService.Brush("DividerBrush"),
            BorderThickness = new Thickness(1),
            Child = new Grid { Children = { expanded, compact } }
        };
        CardAppearance.SetIsCard(root, true);
        CardAppearance.SetIsCard(selector, true);

        var refs = new CardRefs
        {
            AccountId = account.Id,
            Root = root,
            Expanded = expanded,
            Name = name,
            Kind = kindText,
            Uuid = uuid,
            Skin = skin,
            KindBadge = kindBadge,
            Actions = actions,
            SkinButton = skinButton,
            DefaultButton = setDefault,
            RefreshToken = refreshButton,
            Avatar = avatar,
            Initial = initial,
            Compact = compact,
            Selector = selector,
            CompactName = compactName,
            CompactMeta = compactMeta,
            CompactAvatar = compactAvatar,
            CompactInitial = compactInitial
        };

        root.Tapped += (_, args) =>
        {
            if (IsFromButton(args.OriginalSource)) return;
            SelectAccount(refs.AccountId);
        };

        return refs;
    }

    private void SelectAccount(string accountId)
    {
        if (_viewedId == accountId) return;
        _cardAction?.Cancel();
        _viewedId = accountId;
        Refresh();
    }

    private void UpdateCard(CardRefs refs, GameAccount account, bool isCurrent)
    {
        refs.DefaultButton.Visibility = isCurrent ? Visibility.Collapsed : Visibility.Visible;
        refs.Name.Text = account.Name;
        refs.Kind.Text = account.KindText;
        refs.Uuid.Text = FormatUuid(account.EffectiveUuid);

        var skinText = account.HasSkin
            ? $"皮肤 · {(account.SkinSource == "mojang" ? "正版档案" : "本地导入")} · {account.ModelText}"
            : $"默认皮肤 · {(account.SkinModel == "slim" ? "Alex" : "Steve")}";

        refs.Skin.Text = isCurrent ? skinText + " · 默认游戏角色" : skinText;

        refs.CompactName.Text = account.Name;
        refs.CompactMeta.Text = isCurrent ? $"{account.KindText} · 默认游戏角色" : account.KindText;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(refs.Selector, $"查看游戏角色 {account.Name}");

        refs.RefreshToken.Visibility = account.IsMicrosoft ? Visibility.Visible : Visibility.Collapsed;
        if (account.IsMicrosoft)
        {
            refs.RefreshToken.Content = account.HasUsableToken ? "验证授权" : "恢复授权";
            if (!account.HasUsableToken) refs.Skin.Text += " · 需要验证授权";
        }

        refs.KindBadge.Background = account.IsMicrosoft
            ? ThemeService.Brush("BrandSoftBrush")
            : ThemeService.Brush("CardHoverBackgroundBrush");

        refs.Root.BorderBrush = isCurrent
            ? ThemeService.Brush("BrandBrush")
            : ThemeService.Brush("DividerBrush");
        refs.Root.BorderThickness = new Thickness(isCurrent ? 1.5 : 1);

        _ = UpdateAvatarsAsync(refs, account);
    }

    private async Task UpdateAvatarsAsync(CardRefs refs, GameAccount account)
    {
        var version = ++refs.AvatarVersion;
        var role = AccountService.IdentityOf(account);
        ImageSource? source;
        try { source = await SkinService.GetDisplayAvatarAsync(role.AccountId, 104); }
        catch (Exception ex) { Log.Warn("读取衣柜头像失败：" + ex.Message); source = null; }
        if (version != refs.AvatarVersion || _lifetime == null || !AccountService.IsValid(role) ||
            !_cards.TryGetValue(role.AccountId, out var current) || current != refs) return;

        if (source is null)
        {
            refs.Avatar.Visibility = Visibility.Collapsed;
            refs.Initial.Visibility = Visibility.Visible;
            refs.CompactAvatar.Visibility = Visibility.Collapsed;
            refs.CompactInitial.Visibility = Visibility.Visible;
            return;
        }

        refs.Avatar.Source = source;
        refs.Avatar.Visibility = Visibility.Visible;
        refs.Initial.Visibility = Visibility.Collapsed;

        refs.CompactAvatar.Source = source;
        refs.CompactAvatar.Visibility = Visibility.Visible;
        refs.CompactInitial.Visibility = Visibility.Collapsed;
    }

    // ================= 操作 =================

    private async void AddOffline_Click(object sender, RoutedEventArgs e)
    {
        var box = new TextBox
        {
            PlaceholderText = "1–16 个字符，中英文都行",
            MaxLength = 16,
            Text = "Steve",
            FontFamily = FontService.BodyFont
        };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "添加离线账户",
            Content = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock
                    {
                        Text = "离线账户不需要密码，名字就是进游戏里的名字。它也可以挂一张本地皮肤。",
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 13,
                        FontFamily = FontService.BodyFont,
                        Foreground = ThemeService.Brush("SecondaryTextBrush")
                    },
                    box
                }
            },
            PrimaryButtonText = "添加",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary
        };

        FontService.ApplyToDialog(dialog);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var name = box.Text.Trim();
        if (name.Length == 0)
        {
            MainWindow.Instance?.Toast("名字不能为空。", true);
            return;
        }

        GameAccount account;
        try { account = AccountService.AddOffline(name); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MainWindow.Instance?.Toast("保存角色失败，请检查配置目录。", true); return; }
        _viewedId = account.Id;
        MainWindow.Instance?.RefreshAccountUi();
        Refresh();
        MainWindow.Instance?.Toast($"已添加离线账户「{account.Name}」");
    }

    private async void MsLogin_Click(object sender, RoutedEventArgs e)
    {
        if (_lifetime == null) return;

        MsLoginButton.IsEnabled = false;
        try
        {
            var added = await GameAccountDialog.SignInAsync(XamlRoot, null, _lifetime.Token);
            if (added != null)
            {
                _viewedId = added.AccountId;
                Refresh();
                MainWindow.Instance?.RefreshAccountUi();
            }
        }
        finally
        {
            MsLoginButton.IsEnabled = true;
        }
    }

    private async Task RefreshTokenAsync(string accountId)
    {
        var role = AccountService.Capture(accountId);
        if (role?.IsMicrosoft != true || _lifetime == null || _cardAction is { IsCancellationRequested: false }) return;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _cardAction = operation;
        var token = operation.Token;
        try
        {
            await AccountService.ResolveAsync(role, true, token);
            if (!token.IsCancellationRequested && _viewedId == accountId && AccountService.IsValid(role))
                MainWindow.Instance?.Toast($"已验证角色「{role.Name}」。");
        }
        catch (GameReauthenticationRequiredException)
        {
            if (!token.IsCancellationRequested && _viewedId == accountId && AccountService.IsValid(role))
                await GameAccountDialog.SignInAsync(XamlRoot, role, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { if (!token.IsCancellationRequested) MainWindow.Instance?.Toast("保存角色授权失败，请重试。", true); }
        finally { if (_cardAction == operation) _cardAction = null; }
    }

    private async Task RenameOfflineAsync(string accountId)
    {
        var role = AccountService.Capture(accountId);
        if (role?.IsMicrosoft != false) return;
        var name = new TextBox { Header = "新的游戏名", Text = role.Name, MaxLength = 16 };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot, Title = $"为离线角色「{role.Name}」改名", PrimaryButtonText = "确认改名",
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false,
            Content = new StackPanel { Spacing = 12, Children = { name, new TextBlock { TextWrapping = TextWrapping.Wrap,
                Text = "改名会生成新的游戏 UUID。原有世界中的背包和玩家数据仍属于旧 UUID。" } } }
        };
        name.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = name.Text.Trim() is { Length: > 0 } value && value != role.Name;
        FontService.ApplyToDialog(dialog);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try { AccountService.RenameOffline(role, name.Text); }
        catch (InvalidDataException ex) { MainWindow.Instance?.Toast(ex.Message, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { MainWindow.Instance?.Toast("保存角色名失败，请检查配置目录。", true); }
        catch (OperationCanceledException) { MainWindow.Instance?.Toast("该角色已变更，请重新选择。", true); }
    }

    private async Task RemoveAsync(string accountId)
    {
        var account = AccountService.Store.FindById(accountId);
        if (account is null) return;

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"删除账户「{account.Name}」？",
            Content = new TextBlock
            {
                Text = account.IsMicrosoft
                    ? "从启动器移除这个角色和登录凭据。本地衣柜和游玩记录会保留。"
                    : "从启动器移除这个离线角色。本地衣柜和游玩记录会保留。",
                TextWrapping = TextWrapping.Wrap,
                FontFamily = FontService.BodyFont
            },
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };

        FontService.ApplyToDialog(dialog);

        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var token = _lifetime?.Token ?? new CancellationToken(true);
        var identity = AccountService.IdentityOf(account);
        try
        {
            await MigrateAndRemoveAsync(account, identity, token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { MainWindow.Instance?.Toast("未移除角色：" + ex.Message, true); return; }
        try { WardrobeService.Unbind(accountId); }
        catch (Exception ex) { MainWindow.Instance?.Toast("角色已移除，衣柜展示关联未清理：" + ex.Message, true); return; }
        MainWindow.Instance?.RefreshAccountUi();
        Refresh();
        MainWindow.Instance?.Toast($"已删除账户「{account.Name}」");
    }

    private static async Task MigrateAndRemoveAsync(GameAccount account, GameIdentity identity, CancellationToken token)
    {
        await WardrobeService.MigrateAsync(account, token);
        token.ThrowIfCancellationRequested();
        lock (AccountService.Store.Gate)
        {
            var current = AccountService.Store.FindById(identity.AccountId);
            if (current == null || !AccountService.IsValid(identity) || !string.IsNullOrWhiteSpace(current.SkinFile))
                throw new OperationCanceledException("角色或旧皮肤已变更，请重新确认。");
            AccountService.Remove(identity.AccountId);
        }
    }

    // ================= 工具 =================

    private static Button SmallButton(string text)
    {
        return new Button
        {
            Content = text,
            Style = (Style)Application.Current.Resources["CardActionButtonStyle"],
            FontFamily = FontService.BodyFont,
            FontSize = 12,
            MinWidth = 72,
            MinHeight = 32,
            Padding = new Thickness(12, 6, 12, 6)
        };
    }

    private static string FirstLetter(string name) =>
        string.IsNullOrWhiteSpace(name) ? "S" : name.Trim()[..1].ToUpperInvariant();

    private static string FormatUuid(string uuid)
    {
        if (string.IsNullOrEmpty(uuid) || uuid.Length != 32) return uuid;
        return $"{uuid[..8]}…{uuid[^4..]}";
    }

    private static bool IsFromButton(object? source)
    {
        var node = source as DependencyObject;
        while (node is not null)
        {
            if (node is ButtonBase) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

}
