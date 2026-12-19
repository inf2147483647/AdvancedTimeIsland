using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AdvancedTimeIsland.Helpers;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Enums.SettingsWindow;
using ClassIsland.Shared;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace AdvancedTimeIsland.Views.Settings;

[SettingsPageInfo("AdvancedTimeIslandHanfuTemplate", "汉服页面模板", true, SettingsPageCategory.Debug)]
public class HanfuPageTemplate : SettingsPageBase
{
    protected Border? _contentBorder;
    protected List<TextBlock>? _paragraphTextBlocks;
    protected List<TextBlock>? _sectionTextBlocks;
    protected TextBlock? _backTextBlock;
    private Dictionary<int, InfoBarData>? _infoBarData;
    private Dictionary<int, ImgData>? _imgData;
    private Dictionary<int, HideData>? _hideData;
    private Dictionary<int, LoadingData>? _loadingData;
    private Dictionary<Span, string>? _hyperlinkSpanMap;

    /// <summary>是否把「**主标题**：细节」格式的列表条目渲染为主标题常显、细节默认折叠。
    /// 仅在更新日志抽屉开启，汉服页面等其它 markdown 场景保持原样。</summary>
    private bool _collapseListDetails;

    /// <summary>是否把二级标题划分的版本段除首段外全部默认折叠（更新日志抽屉开启）。</summary>
    private bool _collapseOlderVersionSections;

    // ==================== 分屏目录（左屏目录 / 右屏正文） ====================
    /// <summary>目录面板展开时的固定宽度。</summary>
    private const double TocWidth = 200.0;

    /// <summary>点击目录跳转正文的过渡时长（平滑结束、不平滑开始 = ease-out）。</summary>
    private static readonly TimeSpan TocJumpDuration = TimeSpan.FromMilliseconds(500);
    private static readonly IEasing TocJumpEasing = Easing.Parse("0,0,0,1");

    /// <summary>右侧正文滚动容器。</summary>
    private ScrollViewer? _contentScrollViewer;
    /// <summary>可折叠的目录外框（宽度做折叠栏动画，内容固定宽度以便裁剪）。</summary>
    private Border? _tocHost;
    private Border? _tocCard;
    private ScrollViewer? _tocScrollViewer;
    private StackPanel? _tocListPanel;
    private Button? _tocToggleButton;
    private TextBlock? _tocToggleGlyph;
    private TextBlock? _tocTitleTextBlock;
    /// <summary>构建正文时收集到的标题（用于生成目录）。</summary>
    private readonly List<TocHeading> _tocHeadings = new();
    private readonly List<TocItem> _tocItems = new();
    private TocItem? _activeTocItem;
    private DispatcherTimer? _tocJumpTimer;
    private bool _isTocCollapsed;
    /// <summary>是否收集标题：仅完整初始化（带目录 UI）时开启，延迟初始化（渲染到其它面板）不收集。</summary>
    private bool _collectTocHeadings;
    /// <summary>生成目录时收集的最大标题层级（1~3）。</summary>
    private int _tocMaxLevel = 3;

    private sealed class TocHeading
    {
        public required Control Target { get; init; }
        public required string Title { get; init; }
        public required int Level { get; init; }
    }

    private sealed class TocItem
    {
        public required TocHeading Heading { get; init; }
        public required Border Container { get; init; }
        public required TextBlock Text { get; init; }
    }

    public HanfuPageTemplate()
    {
        InitializeComponent();
    }

    protected HanfuPageTemplate(bool delayInitialize)
    {
    }

    protected static IBrush GetAccentBrush()
    {
        if (Application.Current?.TryFindResource("SystemAccentColor", out var colorObj) == true && colorObj is Color accentColor)
        {
            return new SolidColorBrush(accentColor);
        }
        if (Application.Current?.TryFindResource("AccentColor", out var accentObj) == true && accentObj is Color accentColor2)
        {
            return new SolidColorBrush(accentColor2);
        }
        return Brushes.DodgerBlue;
    }

    protected void InitializeComponent()
    {
        _paragraphTextBlocks = new List<TextBlock>();
        _sectionTextBlocks = new List<TextBlock>();
        _tocHeadings.Clear();
        _tocItems.Clear();

        // 返回按钮脱离滚动容器，始终固定在页面顶部
        _backTextBlock = new TextBlock
        {
            Text = "‹ 返回上一级",
            FontSize = 14,
            Foreground = GetAccentBrush(),
            TextDecorations = TextDecorations.Underline,
            Margin = new Thickness(16, 12, 16, 0),
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        _backTextBlock.PointerPressed += OnBackClick;

        _contentBorder = new Border
        {
            Background = ThemeHelper.GetHanfuBackgroundBrush(),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16),
            Margin = new Thickness(16, 12, 16, 16)
        };

        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 8
        };

        // 完整页面初始化时收集标题，供左侧目录使用
        _collectTocHeadings = true;

        try
        {
            BuildContent(panel);
        }
        catch (Exception ex)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"页面内容加载失败: {ex.Message}",
                Foreground = Brushes.Red,
                FontSize = 14,
                Margin = new Thickness(0, 8, 0, 0)
            });
        }

        _contentBorder.Child = panel;

        _contentScrollViewer = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0),
            BringIntoViewOnFocusChange = false,
            Content = _contentBorder
        };
        _contentScrollViewer.ScrollChanged += OnContentScrollChanged;
        // 用户接手滚轮时立即结束目录跳转，避免两套滚动互相抢占
        _contentScrollViewer.PointerWheelChanged += (_, _) => StopTocJump();

        // 左侧目录面板 + 折叠按钮 + 正文分屏（与静态入口共用同一套构建逻辑）
        var splitGrid = BuildTocSplit(_contentScrollViewer);

        // 使用 Grid 将返回按钮固定在顶部，分屏内容占据剩余空间
        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(_backTextBlock, 0);
        Grid.SetRow(splitGrid, 1);
        rootGrid.Children.Add(_backTextBlock);
        rootGrid.Children.Add(splitGrid);

        Content = rootGrid;

        // 鼠标滚轮平滑滚动
        IntroAnimationHelper.EnableSmoothScroll(this);

        // 从主页/上级页面横滑进入时，入场动画已由宿主导航完成时启动，
        // 这里只消费标记（保持状态一致），普通进入方式不受影响
        Loaded += OnLoadedPlaySlideEnter;
    }

    /// <summary>
    /// 当前页面参与“主页 ↔ 子页”横滑转场的控件：根容器的直接子元素
    /// （返回按钮 + 正文分屏），整体滑出/滑入。
    /// </summary>
    /// <remarks>根容器在 <c>InitializeComponent</c> 中固定为 <see cref="Grid"/>，此处直接取用。</remarks>
    protected IEnumerable<Control> PageSlideTargets => ((Panel)Content!).Children;

    /// <summary>页面加载时消费横滑入场标记（动画本身已在 <see cref="IntroAnimationHelper.SlideNavigateAsync"/> 的导航阶段启动）。</summary>
    private void OnLoadedPlaySlideEnter(object? sender, RoutedEventArgs e)
    {
        IntroAnimationHelper.ConsumeSlideEnterEntry();
    }

    /// <summary>以横滑转场跳转到其它设置页（默认视为进入下级页面）。</summary>
    protected void NavigateSlideTo(string pageId, bool forward = true)
    {
        _ = IntroAnimationHelper.SlideNavigateAsync(
            this,
            PageSlideTargets,
            () => FluentAvaloniaCompatibilityHelper.NavigateToSettingsPage(this, pageId),
            forward);
    }

    /// <summary>以横滑转场返回上一级页面（当前页向右滑出、上级页从左侧滑入）。</summary>
    protected void NavigateSlideBack()
    {
        _ = IntroAnimationHelper.SlideNavigateAsync(
            this,
            PageSlideTargets,
            () => FluentAvaloniaCompatibilityHelper.NavigateBack(this),
            forward: false);
    }

    /// <summary>
    /// 把 markdown 渲染为「折叠按钮 | 左侧目录 | 右侧正文滚动」的分屏控件，
    /// 供汉服页面以外的场景（如更新日志抽屉）复用同一套目录能力。
    /// </summary>
    /// <param name="markdown">要渲染的 markdown 文本。</param>
    /// <param name="maxTocLevel">生成目录时收集的最大标题层级（1~3，超出范围自动收敛）。</param>
    /// <param name="collapseListDetails">是否把「**主标题**：细节」格式的列表条目渲染为主标题常显、细节默认折叠（更新日志用）。</param>
    /// <param name="collapseOlderVersionSections">是否把二级标题划分的版本段除首段外全部默认折叠（更新日志用）。</param>
    public static Control RenderMarkdownWithTocToPanel(string markdown, int maxTocLevel = 3, bool collapseListDetails = false, bool collapseOlderVersionSections = false)
    {
        // 延迟初始化构造：不触发页面初始化，仅复用渲染与目录逻辑
        var page = new HanfuPageTemplate(true)
        {
            _tocMaxLevel = Math.Clamp(maxTocLevel, 1, 3),
            _collapseListDetails = collapseListDetails,
            _collapseOlderVersionSections = collapseOlderVersionSections
        };
        page._collectTocHeadings = true;

        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 8
        };
        page.RenderMarkdown(panel, markdown);

        var contentBorder = new Border
        {
            Background = ThemeHelper.GetHanfuBackgroundBrush(),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16),
            Child = panel
        };

        var contentScrollViewer = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0),
            BringIntoViewOnFocusChange = false,
            Content = contentBorder
        };

        page._contentBorder = contentBorder;
        page._contentScrollViewer = contentScrollViewer;
        contentScrollViewer.ScrollChanged += page.OnContentScrollChanged;
        contentScrollViewer.PointerWheelChanged += (_, _) => page.StopTocJump();

        return page.BuildTocSplit(contentScrollViewer);
    }

    /// <summary>构建「目录折叠按钮 | 目录面板 | 正文」分屏（完整页面与静态入口共用）。</summary>
    private Control BuildTocSplit(ScrollViewer contentScrollViewer)
    {
        // 左侧目录面板（先建结构，再填充条目）
        _tocCard = BuildTocCard();
        _tocHost = new Border
        {
            Width = TocWidth,
            Opacity = 1,
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(0, 0, 4, 0),
            Child = _tocCard
        };
        BuildTableOfContents();

        // 目录折叠按钮：始终可见，目录收起后仍可再次展开
        _tocToggleGlyph = new TextBlock
        {
            Text = "‹",
            FontSize = 16,
            Foreground = GetAccentBrush(),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _tocToggleButton = new Button
        {
            Content = _tocToggleGlyph,
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Background = ThemeHelper.GetCardBackgroundBrush(),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, 12, 6, 0),
            IsVisible = _tocItems.Count > 0
        };
        _tocToggleButton.Click += (_, _) => ToggleToc();
        _tocHost.IsVisible = _tocItems.Count > 0;
        if (_tocItems.Count == 0)
        {
            _tocHost.Width = 0;
            _tocHost.Opacity = 0;
        }

        // 分屏：切换按钮 | 目录 | 正文
        var splitGrid = new Grid();
        splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        splitGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_tocToggleButton, 0);
        Grid.SetColumn(_tocHost, 1);
        Grid.SetColumn(contentScrollViewer, 2);
        splitGrid.Children.Add(_tocToggleButton);
        splitGrid.Children.Add(_tocHost);
        splitGrid.Children.Add(contentScrollViewer);
        return splitGrid;
    }

    /// <summary>构建左侧目录卡片骨架（标题 + 可滚动条目区）。</summary>
    private Border BuildTocCard()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _tocTitleTextBlock = new TextBlock
        {
            Text = "目录",
            FontSize = 14,
            FontWeight = FontWeight.Bold,
            Foreground = ThemeHelper.GetTextBrush(),
            Margin = new Thickness(6, 4, 4, 8)
        };
        Grid.SetRow(_tocTitleTextBlock, 0);
        grid.Children.Add(_tocTitleTextBlock);

        _tocListPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 2
        };
        _tocScrollViewer = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            BringIntoViewOnFocusChange = false,
            Content = _tocListPanel
        };
        Grid.SetRow(_tocScrollViewer, 1);
        grid.Children.Add(_tocScrollViewer);

        return new Border
        {
            Width = TocWidth,
            Background = ThemeHelper.GetCardBackgroundBrush(),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 6, 4, 8),
            Margin = new Thickness(0, 12, 8, 12),
            VerticalAlignment = VerticalAlignment.Stretch,
            Child = grid
        };
    }

    /// <summary>把收集到的标题渲染成目录条目，并高亮首个条目。</summary>
    private void BuildTableOfContents()
    {
        if (_tocListPanel == null)
        {
            return;
        }

        foreach (var heading in _tocHeadings)
        {
            var item = CreateTocItem(heading);
            _tocItems.Add(item);
            _tocListPanel.Children.Add(item.Container);
        }

        if (_tocItems.Count > 0)
        {
            SetActiveTocItem(_tocItems[0]);
        }
    }

    private TocItem CreateTocItem(TocHeading heading)
    {
        var text = new TextBlock
        {
            Text = heading.Title,
            FontSize = heading.Level switch { 1 => 14, 2 => 13, _ => 12 },
            FontWeight = FontWeight.Normal,
            Foreground = ThemeHelper.GetSubTextBrush(),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness((heading.Level - 1) * 10, 0, 0, 0)
        };

        var container = new Border
        {
            Child = text,
            Padding = new Thickness(6, 4),
            CornerRadius = new CornerRadius(4),
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand)
        };

        var item = new TocItem { Heading = heading, Container = container, Text = text };
        container.PointerPressed += (_, e) =>
        {
            ScrollToTocItem(item);
            e.Handled = true;
        };
        return item;
    }

    /// <summary>点击目录条目：0.5s ease-out 平滑滚动正文到对应章节。</summary>
    private void ScrollToTocItem(TocItem item)
    {
        if (_contentScrollViewer == null || _contentBorder == null)
        {
            return;
        }

        SetActiveTocItem(item);

        double target = GetHeadingOffset(item.Heading);
        double maxOffset = Math.Max(0, _contentScrollViewer.Extent.Height - _contentScrollViewer.Viewport.Height);
        target = Math.Clamp(target, 0, maxOffset);

        StopTocJump();
        IntroAnimationHelper.StopSmoothScroll(_contentScrollViewer);

        double from = _contentScrollViewer.Offset.Y;
        if (!IntroAnimationHelper.IsEnabled || Math.Abs(target - from) < 0.5)
        {
            _contentScrollViewer.Offset = new Vector(_contentScrollViewer.Offset.X, target);
            return;
        }

        var startedAt = DateTime.Now;
        _tocJumpTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _tocJumpTimer.Tick += (_, _) =>
        {
            double progress = Math.Clamp(
                (DateTime.Now - startedAt).TotalMilliseconds / TocJumpDuration.TotalMilliseconds, 0, 1);
            double y = from + (target - from) * TocJumpEasing.Ease(progress);
            _contentScrollViewer.Offset = new Vector(_contentScrollViewer.Offset.X, y);

            if (progress >= 1)
            {
                _contentScrollViewer.Offset = new Vector(_contentScrollViewer.Offset.X, target);
                StopTocJump();
            }
        };
        _tocJumpTimer.Start();
    }

    private void StopTocJump()
    {
        _tocJumpTimer?.Stop();
        _tocJumpTimer = null;
    }

    /// <summary>标题在正文内容坐标系中的纵向位置。</summary>
    private double GetHeadingOffset(TocHeading heading)
    {
        if (_contentBorder == null)
        {
            return 0;
        }

        var position = heading.Target.TranslatePoint(new Point(0, 0), _contentBorder);
        return position == null ? 0 : Math.Max(0, position.Value.Y - 8);
    }

    private void OnContentScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_tocItems.Count == 0 || _contentScrollViewer == null || _contentBorder == null)
        {
            return;
        }

        double top = _contentScrollViewer.Offset.Y;
        TocItem? current = null;
        foreach (var item in _tocItems)
        {
            var position = item.Heading.Target.TranslatePoint(new Point(0, 0), _contentBorder);
            if (position == null)
            {
                continue;
            }

            if (position.Value.Y <= top + 40)
            {
                current = item;
            }
            else
            {
                break;
            }
        }

        SetActiveTocItem(current ?? _tocItems[0]);
    }

    private void SetActiveTocItem(TocItem item)
    {
        if (ReferenceEquals(_activeTocItem, item))
        {
            return;
        }

        if (_activeTocItem != null)
        {
            _activeTocItem.Text.FontWeight = FontWeight.Normal;
            _activeTocItem.Text.Foreground = ThemeHelper.GetSubTextBrush();
        }

        _activeTocItem = item;
        item.Text.FontWeight = FontWeight.Bold;
        item.Text.Foreground = GetAccentBrush();

        EnsureTocItemVisible(item);
    }

    /// <summary>目录滚动到高亮条目可见的位置（不触发页面级滚动）。</summary>
    private void EnsureTocItemVisible(TocItem item)
    {
        if (_tocScrollViewer == null || _tocListPanel == null || _tocScrollViewer.Viewport.Height <= 0)
        {
            return;
        }

        var position = item.Container.TranslatePoint(new Point(0, 0), _tocListPanel);
        if (position == null)
        {
            return;
        }

        double itemTop = position.Value.Y;
        double itemBottom = itemTop + item.Container.Bounds.Height;
        double viewTop = _tocScrollViewer.Offset.Y;
        double viewBottom = viewTop + _tocScrollViewer.Viewport.Height;

        if (itemTop < viewTop)
        {
            _tocScrollViewer.Offset = new Vector(0, itemTop);
        }
        else if (itemBottom > viewBottom)
        {
            _tocScrollViewer.Offset = new Vector(0, itemBottom - _tocScrollViewer.Viewport.Height);
        }
    }

    /// <summary>展开 / 收起目录，动画节奏与设置页折叠栏一致。</summary>
    private void ToggleToc()
    {
        if (_tocHost == null || _tocToggleGlyph == null)
        {
            return;
        }

        _isTocCollapsed = !_isTocCollapsed;

        if (IntroAnimationHelper.IsEnabled)
        {
            var easing = _isTocCollapsed
                ? IntroAnimationHelper.ExpanderCollapseEasing
                : IntroAnimationHelper.ExpanderExpandEasing;
            _tocHost.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = Layoutable.WidthProperty,
                    Duration = IntroAnimationHelper.ExpanderExpandDuration,
                    Easing = easing
                },
                new DoubleTransition
                {
                    Property = Visual.OpacityProperty,
                    Duration = IntroAnimationHelper.ExpanderExpandDuration,
                    Easing = easing
                }
            };
        }
        else
        {
            _tocHost.Transitions = null;
        }

        _tocHost.Width = _isTocCollapsed ? 0 : TocWidth;
        _tocHost.Opacity = _isTocCollapsed ? 0 : 1;
        _tocHost.IsHitTestVisible = !_isTocCollapsed;
        _tocToggleGlyph.Text = _isTocCollapsed ? "›" : "‹";
    }

    protected virtual void BuildContent(StackPanel panel)
    {
        var markdown = @"**支持的 Markdown 语法：**

> 本示例魔改自 http://leanote.leanote.com/post/markdown-source-code。

# Welcome to ClassIsland! 欢迎来到ClassIsland!

## 1. 排版

**粗体** *斜体*

~~这是一段错误的文本。~~

引用:

> 123123123123

有序列表:
 1. 支持Vim
 2. 支持Emacs

无序列表:

 - 项目1
 - 项目2

## 2. 图片与链接

网络图片:
![banner](https://www.classisland.tech/assets/automation-y0DvcHaz.webp)

WPF 资源图片：

![1690356161339](pack://application:,,,/ClassIsland;component/Assets/AppLogo.png)

链接:[AdvancedTimeIsland项目主页](https://github.com/inf2147483647/AdvancedTimeIsland)

## 3. 标题

以下是各级标题, 最多支持6级标题

# h1：28px一级标题
## h2：21px二级标题
### h3：16px三级标题
#### h4：14px四级标题
##### h5：12px五级标题
###### h6：9px六级标题

## 4. 代码

示例:

    function get(key) {
        return m[key];
    }

代码高亮示例:

```javascript
/**
* nth element in the fibonacci series.
* @param n >= 0
* @return the nth element, >= 0.
*/
function fib(n) {
  var a = 1, b = 1;
  var tmp;
  while (--n >= 0) {
    tmp = a;
    a += b;
    b = tmp;
  }
  return a;
}

document.write(fib(10));
```

```python
class Employee:
   empCount = 0

    def __init__(self, name, salary):
         self.name = name
         self.salary = salary
         Employee.empCount += 1
```

# 5. Markdown 扩展

Markdown 扩展支持:

* 表格

## 5.1 表格

表格示例（简化显示）:

Hanfu | Photo Count
-------- | ---
1 | 5
2 | 4
3 | 6

文本样式

<span style='color:#ff0000'>红色</span>
<span style='font-size:20px'>20号字</span>
<span style='font-weight:bold'>加粗文字</span>
<span style=""font-family: 'Microsoft YaHei', '微软雅黑', sans-serif;"">微软雅黑字体</span>
<span style=""font-family: SimSun, '宋体', serif;"">宋体</span>
<span style=""font-family: 'PingFang SC', '苹方', 'Helvetica Neue', sans-serif;"">苹方字体 (Mac/iOS)</span>
<span style=""font-family: Arial, Helvetica, sans-serif;"">Arial</span>
<span style=""font-family: 'Times New Roman', Times, serif;"">Times New Roman</span>
<span style='font-style:italic'>斜体</span>
<span style='text-decoration:underline'>带下划线</span>
<span style='letter-spacing:2px'>字加宽2px</span>
<span style='line-height:2'>行高2倍</span>
<span style='display:inline-block;padding:5px;'>有内边距</span>
<span style='background-color:#ffff00;'>黄底</span>
<span style='border:1px solid #000000;'>黑色细边框</span>
<span style='border-radius:8px;'>圆角</span>
<span style='opacity:0.5;'>半透明文字</span>
<span style='text-shadow:1px 1px 2px gray;'>带阴影</span>
<span style='cursor:pointer'>鼠标变手</span>
<span style=""color:red; font-size:18px; font-weight:bold; background:#fff2f2; padding:4px 8px; border-radius:4px; cursor:pointer; font-family: 楷体, '宋体', serif;"">楷体红色18px加粗文字，浅红背景圆角变手</span>

> [!tip]
This is a tip

```
> [!tip]
This is a tip
```
or  
```
> [!tip]
> This is a tip
```

---
> [!note]
This is a note

```
> [!note]
This is a note
```
or  
```
> [!note]
> This is a note
```

---
> [!warning]
This is a warning

```
> [!warning]
This is a warning
```
or  
```
> [!warning]
> This is a warning
```

---
> [!caution]
This is a caution

```
> [!caution]
This is a caution
```
or  
```
> [!caution]
> This is a caution
```

---
> [!important]
How to end a tip

Leave one blank line in between

```
> [!tip]
How to end a tip
<!-- One blank line left -->
Leave one blank line in between
```

---
> [a normal info]
This is a normal info

```
> [a normal info]
This is a normal info
```
or  
```
> [a normal info]
> This is a normal info
```

## 6. InfoBar 自定义语法

InfoBar 语法格式：

```
<infobar='type:类型, closable:布尔值'>内容</infobar>
```

类型支持：信息(info)、警告(warning)、错误(error)

<infobar='type:info, closable:false'>这是一条信息提示，不可关闭。</infobar>

<infobar='type:warning, closable:true'>这是一条警告信息，可以点击右上角按钮关闭。</infobar>

<infobar='type:error, closable:true'>这是一条错误信息，可以关闭。</infobar>

<infobar='type:信息, closable:false'>中文类型名称同样支持。</infobar>

<img src='Assets/hanfupage/AdvancedTimeIslandMaMianQunMale.jpg' width='300px' title='马面裙男' alt='加载失败，轻触屏幕'>


<hide clicktime=5000 count=11><img src='https://raw.gitcode.com/inf2147483647/PicBed/raw/main/DSC02575.jpg' width='100%' title='粽锁粥汁，女装只有0次与无数次；别说了，快女装吧'><br>还是被你发现了！人类文明这次凶多吉少了（三体二创），这个宇宙已经救不回来了！（捷德奥特曼第1集）</hide>

强制换行测试：第一行<br>第二行<br>第三行

<hide clicktime=5000 count=11>隐藏多行测试：第一行<br>第二行<br>第三行</hide>

<loading size=20px color='#E70C22'>还没加载完，千万别关机！
";

        RenderMarkdown(panel, markdown);
    }

    /// <summary>
    /// 定位与页面代码文件同名的 Markdown 内容文件（位于插件目录下的 Markdown 文件夹）。
    /// </summary>
    protected static string? ResolveMarkdownPath(string fileName)
    {
        try
        {
            var assemblyLocation = System.Reflection.Assembly.GetExecutingAssembly().Location;
            var pluginDir = string.IsNullOrEmpty(assemblyLocation)
                ? AppContext.BaseDirectory
                : Path.GetDirectoryName(assemblyLocation) ?? AppContext.BaseDirectory;

            // 固定从插件目录读取，保证内容与更新器写入位置一致
            var path = Path.Combine(pluginDir, "Markdown", fileName);
            if (File.Exists(path))
            {
                return path;
            }
        }
        catch
        {
        }

        return null;
    }

    /// <summary>
    /// 读取 Markdown 内容文件的字节数，文件不存在时返回 0。用于判定条目是否已开发。
    /// </summary>
    protected static long GetMarkdownFileSize(string fileName)
    {
        var path = ResolveMarkdownPath(fileName);
        if (path == null)
        {
            return 0;
        }

        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>
    /// 读取与页面代码文件同名的 Markdown 内容文件。
    /// </summary>
    protected static string LoadMarkdownFile(string fileName)
    {
        var path = ResolveMarkdownPath(fileName);
        if (path == null)
        {
            return "";
        }

        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception)
        {
            return "";
        }
    }

    // Markdig pipeline 构建涉及反射装配（1–5ms/次），而所需扩展固定不变，全局复用一个实例。
    private static readonly Markdig.MarkdownPipeline MarkdownPipeline = new Markdig.MarkdownPipelineBuilder()
        .UseEmphasisExtras()
        .UsePipeTables()
        .Build();

    protected void RenderMarkdown(StackPanel panel, string markdown)
    {
        _hyperlinkSpanMap = new Dictionary<Span, string>();
        markdown = StripHtmlComments(markdown);
        markdown = PreprocessAlertBlocks(markdown);
        markdown = PreprocessInfoBars(markdown);
        markdown = PreprocessImgTags(markdown);
        markdown = PreprocessRouteLinks(markdown);
        markdown = PreprocessUnderlineTags(markdown);
        markdown = PreprocessHideTags(markdown);
        markdown = PreprocessLoadingTags(markdown);

        var document = Markdig.Markdown.Parse(markdown, MarkdownPipeline);
        if (!_collapseOlderVersionSections)
        {
            foreach (var block in document)
            {
                var element = ConvertMarkdownBlock(block);
                if (element != null)
                {
                    panel.Children.Add(element);
                }
            }
            return;
        }

        // 更新日志：除第一个二级标题（最新版本）外，其余版本段正文默认折叠，点击标题展开/收起。
        var versionSectionIndex = -1;
        StackPanel? currentCollapsedBody = null;
        foreach (var block in document)
        {
            if (block is HeadingBlock hb && hb.Level == 2)
            {
                versionSectionIndex++;
                var heading = ConvertMarkdownBlock(block);
                if (heading == null)
                {
                    currentCollapsedBody = null;
                    continue;
                }

                if (versionSectionIndex == 0)
                {
                    panel.Children.Add(heading);
                    currentCollapsedBody = null;
                    continue;
                }

                currentCollapsedBody = new StackPanel
                {
                    Orientation = Orientation.Vertical,
                    Spacing = 8
                };
                var bodyHost = IntroAnimationHelper.CreateCollapsibleContentHost(currentCollapsedBody, expanded: false);
                var chevron = new TextBlock
                {
                    Text = "▸",
                    FontSize = 14,
                    Foreground = ThemeHelper.GetSubTextBrush(),
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 12, 6, 0)
                };
                var header = new DockPanel
                {
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Background = Brushes.Transparent
                };
                DockPanel.SetDock(chevron, Dock.Left);
                header.Children.Add(chevron);
                header.Children.Add(heading);
                header.PointerPressed += (_, e) =>
                {
                    bodyHost.IsExpanded = !bodyHost.IsExpanded;
                    chevron.Text = bodyHost.IsExpanded ? "▾" : "▸";
                    e.Handled = true;
                };
                panel.Children.Add(header);
                panel.Children.Add(bodyHost);
                continue;
            }

            var element = ConvertMarkdownBlock(block);
            if (element == null)
            {
                continue;
            }
            if (currentCollapsedBody != null)
            {
                currentCollapsedBody.Children.Add(element);
            }
            else
            {
                panel.Children.Add(element);
            }
        }
    }

    /// <summary>
    /// 供其他页面（如「关于」页更新日志抽屉）复用的 Markdown 渲染入口：
    /// 以延迟初始化构造（不执行页面初始化、无副作用）创建模板实例，把 markdown 渲染进指定 StackPanel。
    /// 支持 Markdig 解析的全部语法（表格、代码块、删除线等）以及模板自带的 alert / info bar / 图片 / 路由链接等扩展。
    /// </summary>
    public static void RenderMarkdownToPanel(StackPanel panel, string markdown)
    {
        var page = new HanfuPageTemplate(true);
        page.RenderMarkdown(panel, markdown);
    }

    private string PreprocessAlertBlocks(string markdown)
    {
        var lines = markdown.Split('\n');
        var result = new List<string>();
        bool inAlert = false;
        bool inCodeBlock = false;

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();

            if (trimmed.StartsWith("```"))
            {
                inCodeBlock = !inCodeBlock;
                if (inAlert)
                {
                    inAlert = false;
                }
                result.Add(line);
                continue;
            }

            if (inCodeBlock)
            {
                if (inAlert)
                {
                    inAlert = false;
                }
                result.Add(line);
                continue;
            }

            if (trimmed.StartsWith("> [!tip]") || trimmed.StartsWith("> [!note]") ||
                trimmed.StartsWith("> [!important]") || trimmed.StartsWith("> [!warning]") ||
                trimmed.StartsWith("> [!caution]") ||
                Regex.IsMatch(trimmed, @"^>\s*\[[^\]!]+\]\s*$"))
            {
                inAlert = true;
                result.Add(line);
            }
            else if (inAlert)
            {
                if (string.IsNullOrWhiteSpace(trimmed))
                {
                    inAlert = false;
                    result.Add(line);
                }
                else if (!trimmed.StartsWith(">"))
                {
                    var spaces = line.Length - line.TrimStart().Length;
                    result.Add(new string(' ', spaces) + "> " + trimmed);
                }
                else
                {
                    result.Add(line);
                }
            }
            else
            {
                result.Add(line);
            }
        }

        return string.Join("\n", result);
    }

    private string PreprocessInfoBars(string markdown)
    {
        _infoBarData = new Dictionary<int, InfoBarData>();
        var lines = markdown.Split('\n');
        var result = new List<string>();
        bool inCodeBlock = false;
        int index = 0;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();

            if (trimmed.StartsWith("```"))
            {
                inCodeBlock = !inCodeBlock;
                result.Add(line);
                continue;
            }

            if (inCodeBlock)
            {
                result.Add(line);
                continue;
            }

            var match = Regex.Match(line, @"<infobar\s*=\s*'([^']*)'>([\s\S]*?)</infobar>", RegexOptions.IgnoreCase);
            if (match.Success)
            {
                var attrs = match.Groups[1].Value;
                var content = match.Groups[2].Value.Trim();

                var infoBarType = InfoBarType.Info;
                var closable = false;

                var typeMatch = Regex.Match(attrs, @"type\s*:\s*(\w+)", RegexOptions.IgnoreCase);
                if (typeMatch.Success)
                {
                    var typeStr = typeMatch.Groups[1].Value.ToLowerInvariant();
                    infoBarType = typeStr switch
                    {
                        "info" or "信息" => InfoBarType.Info,
                        "warning" or "警告" => InfoBarType.Warning,
                        "error" or "错误" => InfoBarType.Error,
                        _ => InfoBarType.Info
                    };
                }

                var closableMatch = Regex.Match(attrs, @"closable\s*:\s*(true|false)", RegexOptions.IgnoreCase);
                if (closableMatch.Success)
                {
                    closable = bool.Parse(closableMatch.Groups[1].Value);
                }

                _infoBarData[index] = new InfoBarData
                {
                    Type = infoBarType,
                    Closable = closable,
                    Content = content
                };

                result.Add($"INFOBARBLOCK{index}END");
                result.Add("");
                index++;
            }
            else
            {
                result.Add(line);
            }
        }

        return string.Join("\n", result);
    }

    private string PreprocessRouteLinks(string markdown)
    {
        var lines = markdown.Split('\n');
        var result = new List<string>();
        bool inCodeBlock = false;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("```"))
            {
                inCodeBlock = !inCodeBlock;
                result.Add(line);
                continue;
            }

            if (inCodeBlock)
            {
                result.Add(line);
                continue;
            }

            var newLine = System.Text.RegularExpressions.Regex.Replace(
                line,
                @"\[route:([^\]]+)\](?!\()",
                m => $"[{m.Groups[1].Value}](route:{m.Groups[1].Value})",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            newLine = System.Text.RegularExpressions.Regex.Replace(
                newLine,
                @"\[([^\]]+)\]\(route:([^\)]+)\)",
                m => $"[{m.Groups[1].Value}]({RouteUrlPrefix}{m.Groups[2].Value})",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            result.Add(newLine);
        }

        return string.Join("\n", result);
    }

    private string PreprocessUnderlineTags(string markdown)
    {
        var lines = markdown.Split('\n');
        var result = new List<string>();
        bool inCodeBlock = false;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("```"))
            {
                inCodeBlock = !inCodeBlock;
                result.Add(line);
                continue;
            }

            if (inCodeBlock)
            {
                result.Add(line);
                continue;
            }

            var newLine = System.Text.RegularExpressions.Regex.Replace(
                line,
                @"<underline\s+style\s*=\s*['""]\s*(single|wave|double)\s*['""]\s*>(.*?)</underline>",
                m =>
                {
                    var style = m.Groups[1].Value.ToLowerInvariant();
                    var innerText = m.Groups[2].Value;
                    return $"<span style=\"text-decoration: underline {style}\">{innerText}</span>";
                },
                System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);

            result.Add(newLine);
        }

        return string.Join("\n", result);
    }

    private string PreprocessHideTags(string markdown)
    {
        _hideData = new Dictionary<int, HideData>();
        var lines = markdown.Split('\n');
        var result = new List<string>();
        bool inCodeBlock = false;
        int index = 0;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("```"))
            {
                inCodeBlock = !inCodeBlock;
                result.Add(line);
                continue;
            }

            if (inCodeBlock)
            {
                result.Add(line);
                continue;
            }

            var processed = Regex.Replace(
                line,
                @"<hide\s+clicktime\s*=\s*(\d+)\s+count\s*=\s*(\d+)\s*>([\s\S]*?)</hide>",
                match =>
                {
                    var clicktime = int.Parse(match.Groups[1].Value);
                    var count = int.Parse(match.Groups[2].Value);
                    var content = match.Groups[3].Value;

                    // 检测内部文本颜色（排除 background-color）
                    string? detectedColor = null;
                    var colorMatch = Regex.Match(
                        content,
                        @"(?<!-)color\s*:\s*(#[0-9a-fA-F]{3,8}|[a-zA-Z]+)",
                        RegexOptions.IgnoreCase);
                    if (colorMatch.Success)
                    {
                        detectedColor = colorMatch.Groups[1].Value;
                    }

                    int currentId = index;
                    _hideData![currentId] = new HideData
                    {
                        ClickTime = clicktime,
                        Count = count,
                        Content = content,
                        DetectedColor = detectedColor
                    };
                    index++;

                    // 使用内联占位符，不加换行符，确保只有被 hide 包裹的文本部分有背景
                    var placeholder = $"HIDEINLINE{currentId}END";
                    return placeholder;
                },
                RegexOptions.IgnoreCase);

            result.Add(processed);
        }

        return string.Join("\n", result);
    }

    private string PreprocessLoadingTags(string markdown)
    {
        _loadingData = new Dictionary<int, LoadingData>();
        var lines = markdown.Split('\n');
        var result = new List<string>();
        bool inCodeBlock = false;
        int index = 0;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("```"))
            {
                inCodeBlock = !inCodeBlock;
                result.Add(line);
                continue;
            }

            if (inCodeBlock)
            {
                result.Add(line);
                continue;
            }

            var processed = Regex.Replace(
                line,
                @"<loading\s+size\s*=\s*([\d.]+)px\s*(?:color\s*=\s*['""]?([^'""\s>]+)['""]?\s*)?>",
                match =>
                {
                    var size = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                    var color = match.Groups[2].Success ? match.Groups[2].Value : null;
                    int currentId = index;
                    _loadingData![currentId] = new LoadingData { Size = size, Color = color };
                    index++;
                    // 使用内联占位符，不加换行符，确保同一行的多个 loading 保持在同一段落内
                    return $"LOADINGINLINE{currentId}END";
                },
                RegexOptions.IgnoreCase);

            result.Add(processed);
        }

        return string.Join("\n", result);
    }

    private string PreprocessImgTags(string markdown)
    {
        _imgData = new Dictionary<int, ImgData>();
        int index = 0;

        var lines = markdown.Split('\n');
        var result = new List<string>();
        bool inCodeBlock = false;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("```"))
            {
                inCodeBlock = !inCodeBlock;
                result.Add(line);
                continue;
            }

            if (inCodeBlock)
            {
                result.Add(line);
                continue;
            }

            var processed = Regex.Replace(
                line,
                @"<img\s+([^>]*?)\s*/?>",
                match =>
                {
                    var attrs = match.Groups[1].Value;

                    var srcMatch = Regex.Match(attrs, @"src\s*=\s*'([^']*)'", RegexOptions.IgnoreCase);
                    var widthMatch = Regex.Match(attrs, @"width\s*=\s*'([^']*)'", RegexOptions.IgnoreCase);
                    var heightMatch = Regex.Match(attrs, @"height\s*=\s*'([^']*)'", RegexOptions.IgnoreCase);
                    var titleMatch = Regex.Match(attrs, @"title\s*=\s*'([^']*)'", RegexOptions.IgnoreCase);
                    var altMatch = Regex.Match(attrs, @"alt\s*=\s*'([^']*)'", RegexOptions.IgnoreCase);

                    var src = srcMatch.Success ? srcMatch.Groups[1].Value.Trim() : "";
                    var width = widthMatch.Success ? widthMatch.Groups[1].Value.Trim() : "";
                    var height = heightMatch.Success ? heightMatch.Groups[1].Value.Trim() : "auto";
                    var title = titleMatch.Success ? titleMatch.Groups[1].Value.Trim() : "";
                    var alt = altMatch.Success ? altMatch.Groups[1].Value.Trim() : "";

                    _imgData[index] = new ImgData
                    {
                        Src = src,
                        Width = width,
                        Height = height,
                        Title = title,
                        Alt = alt
                    };

                    var placeholder = $"IMGINLINE{index}END";
                    index++;
                    return placeholder;
                },
                RegexOptions.IgnoreCase);

            result.Add(processed);
        }

        return string.Join("\n", result);
    }

    private string StripHtmlComments(string markdown)
    {
        var lines = markdown.Split('\n');
        var result = new List<string>();
        bool inCodeBlock = false;

        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("```"))
            {
                inCodeBlock = !inCodeBlock;
                result.Add(line);
                continue;
            }

            if (inCodeBlock)
            {
                result.Add(line);
                continue;
            }

            var processedLine = Regex.Replace(line, @"<!--[\s\S]*?-->", "", RegexOptions.Singleline);
            result.Add(processedLine);
        }

        return string.Join("\n", result);
    }

    private Control? ConvertMarkdownBlock(MarkdownObject block)
    {
        if (block is ParagraphBlock p2 && TryGetInfoBarPlaceholder(p2, out int infoBarIndex))
        {
            return ConvertInfoBar(infoBarIndex);
        }

        return block switch
        {
            HeadingBlock heading => ConvertHeading(heading),
            ParagraphBlock paragraph => ConvertParagraph(paragraph),
            CodeBlock code => ConvertCodeBlock(code),
            QuoteBlock quote => ConvertQuoteBlock(quote),
            ListBlock list => ConvertListBlock(list),
            Markdig.Extensions.Tables.Table table => ConvertTableBlock(table),
            ThematicBreakBlock => ConvertThematicBreak(),
            _ => null
        };
    }

    private bool TryGetInfoBarPlaceholder(ParagraphBlock paragraph, out int index)
    {
        index = -1;
        var text = ExtractParagraphText(paragraph);
        var match = Regex.Match(text, @"^INFOBARBLOCK(\d+)END$");
        if (match.Success && _infoBarData != null)
        {
            index = int.Parse(match.Groups[1].Value);
            return _infoBarData.ContainsKey(index);
        }
        return false;
    }

    private enum InlinePlaceholderType { Loading, Hide, Img }

    private record InlinePlaceholder(InlinePlaceholderType Type, int Id);

    private static readonly Regex InlinePlaceholderRegex = new Regex(
        @"(?:LOADINGINLINE(\d+)END)|(?:HIDEINLINE(\d+)END)|(?:IMGINLINE(\d+)END)", RegexOptions.Compiled);

    private List<object> SplitInline(string text)
    {
        var result = new List<object>();
        var matches = InlinePlaceholderRegex.Matches(text);
        int pos = 0;
        foreach (Match match in matches)
        {
            if (match.Index > pos)
            {
                result.Add(text.Substring(pos, match.Index - pos));
            }
            if (match.Groups[1].Success)
            {
                int id = int.Parse(match.Groups[1].Value);
                if (_loadingData != null && _loadingData.ContainsKey(id))
                    result.Add(new InlinePlaceholder(InlinePlaceholderType.Loading, id));
                else
                    result.Add(match.Value);
            }
            else if (match.Groups[2].Success)
            {
                int id = int.Parse(match.Groups[2].Value);
                if (_hideData != null && _hideData.ContainsKey(id))
                    result.Add(new InlinePlaceholder(InlinePlaceholderType.Hide, id));
                else
                    result.Add(match.Value);
            }
            else if (match.Groups[3].Success)
            {
                int id = int.Parse(match.Groups[3].Value);
                if (_imgData != null && _imgData.ContainsKey(id))
                    result.Add(new InlinePlaceholder(InlinePlaceholderType.Img, id));
                else
                    result.Add(match.Value);
            }
            pos = match.Index + match.Length;
        }
        if (pos < text.Length)
        {
            result.Add(text.Substring(pos));
        }
        return result;
    }

    private string ExtractParagraphText(ParagraphBlock paragraph)
    {
        if (paragraph.Inline == null) return "";
        var sb = new System.Text.StringBuilder();
        CollectInlineText(paragraph.Inline, sb);
        return sb.ToString().Trim();
    }

    private static void CollectInlineText(Markdig.Syntax.Inlines.Inline inline, System.Text.StringBuilder sb)
    {
        if (inline is Markdig.Syntax.Inlines.LiteralInline literal)
        {
            sb.Append(literal.Content.ToString());
        }
        else if (inline is Markdig.Syntax.Inlines.ContainerInline container)
        {
            var child = container.FirstChild;
            while (child != null)
            {
                CollectInlineText(child, sb);
                child = child.NextSibling;
            }
        }
    }

    private const string RouteUrlPrefix = "http://route.local/";

    private Span CreateHyperlink(string url, string displayText, TextBlock? parentTextBlock = null)
    {
        var span = new Span
        {
            Foreground = GetAccentBrush(),
            TextDecorations = TextDecorations.Underline
        };

        span.Inlines.Add(new Run { Text = displayText });
        _hyperlinkSpanMap![span] = url;
        return span;
    }

    private static void ApplyParentDecorationsToHyperlink(Span parentSpan, Span hyperlink)
    {
        if (parentSpan.TextDecorations == null) return;
        var combined = new TextDecorationCollection();
        if (hyperlink.TextDecorations != null)
            foreach (var d in hyperlink.TextDecorations)
                combined.Add(d);
        foreach (var d in parentSpan.TextDecorations)
            combined.Add(d);
        hyperlink.TextDecorations = combined;
    }

    private Dictionary<Span, (int Offset, int Length)> FinalizeHyperlinkLayout(TextBlock textBlock)
    {
        var result = new Dictionary<Span, (int, int)>();
        if (_hyperlinkSpanMap == null || _hyperlinkSpanMap.Count == 0) return result;

        var offset = 0;
        ComputeSpanOffsetsRecursive(textBlock.Inlines, ref offset, result);
        return result;
    }

    private void ComputeSpanOffsetsRecursive(InlineCollection inlines, ref int offset, Dictionary<Span, (int, int)> result)
    {
        foreach (var inline in inlines)
        {
            if (inline is Run run)
            {
                offset += run.Text.Length;
            }
            else if (inline is Span span)
            {
                int startOffset = offset;
                ComputeSpanOffsetsRecursive(span.Inlines, ref offset, result);
                int length = offset - startOffset;
                if (_hyperlinkSpanMap!.ContainsKey(span))
                {
                    result[span] = (startOffset, length);
                }
            }
            else if (inline is InlineUIContainer container)
            {
                if (container.Child is TextBlock tb)
                    offset += tb.Text?.Length ?? 0;
            }
        }
    }

    private void AttachHyperlinkClickHandler(TextBlock textBlock)
    {
        if (_hyperlinkSpanMap == null || _hyperlinkSpanMap.Count == 0) return;

        // 为当前 TextBlock 计算其专属的超链接偏移量，避免其他段落链接的"扩散"误触发
        var spanOffsets = FinalizeHyperlinkLayout(textBlock);
        if (spanOffsets.Count == 0) return;

        textBlock.PointerReleased += (s, e) =>
        {
            // 防止"链接扩散"：只处理直接点击 TextBlock 文本区域的情况
            // 点击 InlineUIContainer 子控件（hide/loading/img）时 e.Source 为子控件而非 TextBlock，直接忽略
            if (!ReferenceEquals(e.Source, textBlock)) return;

            var position = e.GetPosition(textBlock);
            var textLayout = textBlock.TextLayout;
            if (textLayout == null) return;

            foreach (var (span, range) in spanOffsets)
            {
                if (IsPositionInHyperlink(textLayout, range, position))
                {
                    OpenLink(_hyperlinkSpanMap![span]);
                    e.Handled = true;
                    return;
                }
            }
        };

        textBlock.PointerMoved += (s, e) =>
        {
            // 同上：忽略 InlineUIContainer 子控件的鼠标移动，避免在非链接区域显示手型光标
            if (!ReferenceEquals(e.Source, textBlock)) return;

            var position = e.GetPosition(textBlock);
            var textLayout = textBlock.TextLayout;
            if (textLayout == null) return;

            bool overLink = false;
            foreach (var (_, range) in spanOffsets)
            {
                if (IsPositionInHyperlink(textLayout, range, position))
                {
                    overLink = true;
                    break;
                }
            }
            textBlock.Cursor = overLink ? new Cursor(StandardCursorType.Hand) : null;
        };
    }

    private static bool IsPositionInHyperlink(TextLayout textLayout, (int Offset, int Length) range, Point position)
    {
        if (range.Length <= 0) return false;

        var rects = textLayout.HitTestTextRange(range.Offset, range.Length);
        foreach (var rect in rects)
        {
            if (rect.Contains(position))
                return true;
        }
        return false;
    }

    private static string NormalizeRouteUrl(string url)
    {
        if (url.StartsWith(RouteUrlPrefix, StringComparison.Ordinal))
            return "route:" + url.Substring(RouteUrlPrefix.Length);
        return url;
    }

    private Control ConvertThematicBreak()
    {
        return new Border
        {
            Background = ThemeHelper.GetSeparatorBrush(),
            Height = 1,
            Margin = new Thickness(0, 8, 0, 8)
        };
    }

    private Control ConvertHeading(HeadingBlock heading)
    {
        var fontSize = heading.Level switch
        {
            1 => 28.0,
            2 => 21.0,
            3 => 16.0,
            4 => 14.0,
            5 => 12.0,
            6 => 9.0,
            _ => 14.0
        };

        var textBlock = new TextBlock
        {
            FontSize = fontSize,
            FontWeight = FontWeight.Bold,
            Foreground = heading.Level <= 2 ? ThemeHelper.GetLightBlueBrush() : ThemeHelper.GetTextBrush(),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 4)
        };

        if (heading.Inline != null)
        {
            foreach (var inline in ConvertInline(heading.Inline, textBlock))
            {
                textBlock.Inlines.Add(inline);
            }
        }

        if (heading.Level <= 2)
        {
            _sectionTextBlocks?.Add(textBlock);
        }

        if (_collectTocHeadings && heading.Level <= _tocMaxLevel)
        {
            var title = ExtractHeadingText(heading.Inline);
            if (!string.IsNullOrWhiteSpace(title))
            {
                _tocHeadings.Add(new TocHeading
                {
                    Target = textBlock,
                    Title = title,
                    Level = heading.Level
                });
            }
        }

        AttachHyperlinkClickHandler(textBlock);
        return textBlock;
    }

    /// <summary>提取标题的纯文本（去掉 Markdown 强调标记），用于目录显示。</summary>
    private static string ExtractHeadingText(Markdig.Syntax.Inlines.ContainerInline? inline)
    {
        if (inline == null)
        {
            return "";
        }

        var sb = new System.Text.StringBuilder();
        CollectInlineText(inline, sb);
        return sb.ToString().Trim();
    }

    private Control ConvertParagraph(ParagraphBlock paragraph)
    {
        // 更新日志专用：「**主标题**：细节」格式的列表条目，细节默认折叠
        if (_collapseListDetails && TryConvertCollapsibleDetailParagraph(paragraph) is { } collapsible)
        {
            return collapsible;
        }

        var segments = new List<ParagraphSegment>();
        var imagePanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 4
        };

        var templateTextBlock = CreateParagraphTextBlock();
        CollectParagraphSegments(paragraph.Inline, segments, imagePanel, templateTextBlock);

        var result = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(0, 0, 0, 4),
            Spacing = 0
        };

        var currentTextBlock = CreateParagraphTextBlock();

        foreach (var segment in segments)
        {
            if (segment.Type == ParagraphSegmentType.BlockStyledSpan)
            {
                if (currentTextBlock.Inlines.Count > 0)
                {
                    result.Children.Add(currentTextBlock);
                    _paragraphTextBlocks?.Add(currentTextBlock);
                    AttachHyperlinkClickHandler(currentTextBlock);
                    currentTextBlock = CreateParagraphTextBlock();
                }

                var border = new Border();
                ParseBorderStyle(segment.StyleText!, border);

                var spanContent = new Span();
                ApplySpanStyle(spanContent, segment.StyleText!);

                foreach (var inline in segment.Inlines!)
                {
                    if (inline is Span hyperlink && _hyperlinkSpanMap!.ContainsKey(hyperlink))
                        ApplyParentDecorationsToHyperlink(spanContent, hyperlink);
                    spanContent.Inlines.Add(inline);
                }

                var innerTextBlock = new TextBlock
                    {
                        Inlines = { spanContent },
                        Margin = new Thickness(0),
                        Padding = new Thickness(0),
                        FontSize = 14,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = ThemeHelper.GetSubTextBrush()
                    };

                    // 处理 cursor:pointer 和 letter-spacing
                    if (segment.StyleText!.Contains("cursor:pointer"))
                    {
                        innerTextBlock.Cursor = new Cursor(StandardCursorType.Hand);
                    }
                    
                    var letterSpacingMatch = System.Text.RegularExpressions.Regex.Match(segment.StyleText, @"letter-spacing:\s*([\d.]+)(?:px)?", 
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (letterSpacingMatch.Success && double.TryParse(letterSpacingMatch.Groups[1].Value, out double letterSpacing))
                    {
                        innerTextBlock.LetterSpacing = letterSpacing;
                    }

                    border.Child = innerTextBlock;
                    AttachHyperlinkClickHandler(innerTextBlock);
                    result.Children.Add(border);
            }
            else if (segment.Type == ParagraphSegmentType.InlineStyledSpan)
            {
                var styledSpan = new Span();
                ApplySpanStyle(styledSpan, segment.StyleText!);
                foreach (var inline in segment.Inlines!)
                {
                    if (inline is Span hyperlink && _hyperlinkSpanMap!.ContainsKey(hyperlink))
                        ApplyParentDecorationsToHyperlink(styledSpan, hyperlink);
                    styledSpan.Inlines.Add(inline);
                }
                currentTextBlock.Inlines.Add(styledSpan);
            }
            else if (segment.Type == ParagraphSegmentType.Text)
            {
                foreach (var inline in segment.Inlines!)
                {
                    currentTextBlock.Inlines.Add(inline);
                }
            }
        }

        if (currentTextBlock.Inlines.Count > 0 || !string.IsNullOrEmpty(currentTextBlock.Text))
        {
            result.Children.Add(currentTextBlock);
            _paragraphTextBlocks?.Add(currentTextBlock);
            AttachHyperlinkClickHandler(currentTextBlock);
        }

        if (imagePanel.Children.Count > 0)
        {
            result.Children.Add(imagePanel);
        }

        if (result.Children.Count == 1)
        {
            var child = result.Children[0];
            result.Children.Remove(child);
            return child;
        }

        return result;
    }

    private TextBlock CreateParagraphTextBlock()
    {
        var tb = new TextBlock
        {
            FontSize = 14,
            Foreground = ThemeHelper.GetSubTextBrush(),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Stretch
        };
        return tb;
    }

    /// <summary>FA 折叠栏同款 chevron 图标（Segoe 图标字体的 ChevronRight）。</summary>
    private const string ChevronRightGlyph = "\uE76C";

    /// <summary>
    /// 把「**主标题**：细节」格式的段落渲染为主标题（可点击）+ 默认折叠的细节区。
    /// 段落必须以加粗片段开头、紧跟全角或半角冒号，且冒号后还有内容；不符合格式的段落返回 null 走普通渲染。
    /// </summary>
    private Control? TryConvertCollapsibleDetailParagraph(ParagraphBlock paragraph)
    {
        if (paragraph.Inline?.FirstChild is not EmphasisInline { DelimiterChar: '*', DelimiterCount: 2 } title)
        {
            return null;
        }

        if (title.NextSibling is not LiteralInline colonLiteral)
        {
            return null;
        }

        var colonText = colonLiteral.Content.ToString();
        if (colonText.Length == 0 || (colonText[0] != '：' && colonText[0] != ':'))
        {
            return null;
        }

        var detailText = colonText.Substring(1);
        if (string.IsNullOrWhiteSpace(detailText) && colonLiteral.NextSibling == null)
        {
            return null;
        }

        // 主标题：加粗部分原样渲染（保留内联样式），左侧配折叠箭头
        var titleTextBlock = CreateParagraphTextBlock();
        titleTextBlock.Foreground = ThemeHelper.GetTextBrush();
        foreach (var inline in ConvertInline(title, titleTextBlock))
        {
            titleTextBlock.Inlines!.Add(inline);
        }
        AttachHyperlinkClickHandler(titleTextBlock);

        // 折叠箭头：沿用 FA 折叠栏同款 chevron 图标（Segoe 图标字体 E76C），
        // 用 Viewbox 放大到约 3 倍，布局仍只占 18×18，不会把行高撑大
        var chevron = new Viewbox
        {
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            Child = new TextBlock
            {
                Text = ChevronRightGlyph,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets, Segoe UI Symbol"),
                FontSize = 12,
                Foreground = GetAccentBrush(),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        // 箭头随展开旋转 90°，时长 / 缓动与折叠栏展开动画一致（动画级别“禁用”时直接跳变）
        var chevronRotate = new RotateTransform();
        chevron.RenderTransform = chevronRotate;
        chevron.RenderTransformOrigin = RelativePoint.Center;
        DoubleTransition? chevronTransition = null;
        if (IntroAnimationHelper.IsEnabled)
        {
            chevronTransition = new DoubleTransition
            {
                Property = RotateTransform.AngleProperty,
                Duration = IntroAnimationHelper.ExpanderExpandDuration,
                Easing = IntroAnimationHelper.ExpanderExpandEasing
            };
            chevronRotate.Transitions = new Transitions { chevronTransition };
        }

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*")
        };
        Grid.SetColumn(chevron, 0);
        Grid.SetColumn(titleTextBlock, 1);
        headerGrid.Children.Add(chevron);
        headerGrid.Children.Add(titleTextBlock);

        var header = new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(0, 2),
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = headerGrid
        };

        // 细节：冒号之后的剩余内容，默认折叠
        var detailTextBlock = CreateParagraphTextBlock();
        AppendTextWithLineBreaks(detailTextBlock, detailText);
        for (var sibling = colonLiteral.NextSibling; sibling != null; sibling = sibling.NextSibling)
        {
            foreach (var inline in ConvertInline(sibling, detailTextBlock))
            {
                detailTextBlock.Inlines!.Add(inline);
            }
        }
        AttachHyperlinkClickHandler(detailTextBlock);

        // 与插件自制折叠栏同一套展开动画：容器高度 333ms 过渡 + 内容贴着底边滑入 / 滑出
        var detailContent = new Border
        {
            Padding = new Thickness(10, 2, 0, 2),
            BorderThickness = new Thickness(2, 0, 0, 0),
            BorderBrush = GetAccentBrush(),
            Child = detailTextBlock
        };

        var detailHost = IntroAnimationHelper.CreateCollapsibleContentHost(detailContent);
        detailHost.Margin = new Thickness(2, 2, 0, 4);

        header.PointerPressed += (_, e) =>
        {
            var expanding = !detailHost.IsExpanded;
            if (chevronTransition != null)
            {
                chevronTransition.Easing = expanding
                    ? IntroAnimationHelper.ExpanderExpandEasing
                    : IntroAnimationHelper.ExpanderCollapseEasing;
            }
            chevronRotate.Angle = expanding ? 90 : 0;
            detailHost.IsExpanded = expanding;
            e.Handled = true;
        };

        var container = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 0
        };
        container.Children.Add(header);
        container.Children.Add(detailHost);
        return container;
    }

    /// <summary>把一段纯文本按 &lt;br&gt; 拆行后追加到 TextBlock。</summary>
    private void AppendTextWithLineBreaks(TextBlock textBlock, string text)
    {
        foreach (var (part, isBreak) in SplitTextWithBr(text))
        {
            if (isBreak)
            {
                textBlock.Inlines!.Add(new LineBreak());
            }
            else if (!string.IsNullOrEmpty(part))
            {
                textBlock.Inlines!.Add(new Run { Text = part });
            }
        }
    }

    private enum ParagraphSegmentType
    {
        Text,
        InlineStyledSpan,
        BlockStyledSpan
    }

    private class ParagraphSegment
    {
        public ParagraphSegmentType Type { get; set; }
        public string? StyleText { get; set; }
        public List<Avalonia.Controls.Documents.Inline>? Inlines { get; set; } = new List<Avalonia.Controls.Documents.Inline>();
    }

    private void CollectParagraphSegments(Markdig.Syntax.Inlines.Inline? inline, List<ParagraphSegment> segments, StackPanel imagePanel, TextBlock? parentTextBlock = null)
    {
        if (inline == null) return;

        if (inline is LiteralInline literal)
        {
            var text = literal.Content.ToString();
            var routeMatch = System.Text.RegularExpressions.Regex.Match(text, @"^\[route:([^\]]+)\]$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (routeMatch.Success)
            {
                var pageName = routeMatch.Groups[1].Value;
                var url = "route:" + pageName;
                var hyperlink = CreateHyperlink(url, pageName, parentTextBlock);
                if (segments.Count == 0 || segments[segments.Count - 1].Type != ParagraphSegmentType.Text)
                {
                    segments.Add(new ParagraphSegment { Type = ParagraphSegmentType.Text });
                }
                segments[segments.Count - 1].Inlines!.Add(hyperlink);
            }
            else
            {
                // 检测内联占位符（loading / hide），拆分文本
                var parts = SplitInline(text);
                foreach (var part in parts)
                {
                    if (part is string textPart)
                    {
                        if (textPart.Length > 0)
                        {
                            // 按 <br> 拆分文本，支持强制换行
                            foreach (var (brText, isBr) in SplitTextWithBr(textPart))
                            {
                                if (segments.Count == 0 || segments[segments.Count - 1].Type != ParagraphSegmentType.Text)
                                {
                                    segments.Add(new ParagraphSegment { Type = ParagraphSegmentType.Text });
                                }
                                if (isBr)
                                {
                                    segments[segments.Count - 1].Inlines!.Add(new LineBreak());
                                }
                                else if (!string.IsNullOrEmpty(brText))
                                {
                                    segments[segments.Count - 1].Inlines!.Add(new Run { Text = brText });
                                }
                            }
                        }
                    }
                    else if (part is InlinePlaceholder placeholder)
                    {
                        Control control = placeholder.Type switch
                        {
                            InlinePlaceholderType.Loading => ConvertLoading(placeholder.Id),
                            InlinePlaceholderType.Hide => ConvertHide(placeholder.Id),
                            InlinePlaceholderType.Img => ConvertImg(placeholder.Id, isInline: true),
                            _ => new Border()
                        };
                        var container = new InlineUIContainer(control);
                        if (segments.Count == 0 || segments[segments.Count - 1].Type != ParagraphSegmentType.Text)
                        {
                            segments.Add(new ParagraphSegment { Type = ParagraphSegmentType.Text });
                        }
                        segments[segments.Count - 1].Inlines!.Add(container);
                    }
                }
            }
        }
        else if (inline is EmphasisInline emphasis)
        {
            Span styledSpan = new Span();
            if (emphasis.DelimiterChar == '*')
            {
                if (emphasis.DelimiterCount == 2)
                    styledSpan.FontWeight = FontWeight.Bold;
                else
                    styledSpan.FontStyle = FontStyle.Italic;
            }
            else if (emphasis.DelimiterChar == '~')
            {
                styledSpan.TextDecorations = CreateStrikethroughDecoration();
            }

            foreach (var child in emphasis)
            {
                var childSegments = new List<ParagraphSegment>();
                CollectParagraphSegments(child, childSegments, imagePanel, parentTextBlock);
                foreach (var childSegment in childSegments)
                {
                    if (childSegment.Type == ParagraphSegmentType.Text)
                    {
                        foreach (var item in childSegment.Inlines!)
                        {
                            if (item is Span hyperlink && _hyperlinkSpanMap!.ContainsKey(hyperlink))
                                ApplyParentDecorationsToHyperlink(styledSpan, hyperlink);
                            styledSpan.Inlines.Add(item);
                        }
                    }
                    else
                    {
                        segments.Add(childSegment);
                    }
                }
            }

            if (segments.Count == 0 || segments[segments.Count - 1].Type != ParagraphSegmentType.Text)
            {
                segments.Add(new ParagraphSegment { Type = ParagraphSegmentType.Text });
            }
            segments[segments.Count - 1].Inlines!.Add(styledSpan);
        }
        else if (inline is Markdig.Syntax.Inlines.CodeInline code)
        {
            var codeText = code.Content.ToString();
            var isUrl = codeText.StartsWith("http://") || codeText.StartsWith("https://") || codeText.StartsWith("route:");

            if (isUrl)
            {
                var url = NormalizeRouteUrl(codeText);
                var hyperlink = CreateHyperlink(url, codeText, parentTextBlock);
                if (segments.Count == 0 || segments[segments.Count - 1].Type != ParagraphSegmentType.Text)
                {
                    segments.Add(new ParagraphSegment { Type = ParagraphSegmentType.Text });
                }
                segments[segments.Count - 1].Inlines!.Add(hyperlink);
            }
            else
            {
                var isDark = ThemeHelper.IsDarkTheme();
                var codeSpan = new Span
                {
                    Background = isDark ? new SolidColorBrush(Color.Parse("#3c3c3c")) : new SolidColorBrush(Color.Parse("#f0f0f0")),
                    FontFamily = new FontFamily("Consolas, Courier New, monospace"),
                    FontSize = 13
                };
                codeSpan.Inlines.Add(new Run { Text = " " + codeText + " " });
                if (segments.Count == 0 || segments[segments.Count - 1].Type != ParagraphSegmentType.Text)
                {
                    segments.Add(new ParagraphSegment { Type = ParagraphSegmentType.Text });
                }
                segments[segments.Count - 1].Inlines!.Add(codeSpan);
            }
        }
        else if (inline is LinkInline link)
        {
            if (link.IsImage)
            {
                var imageControl = CreateImageControl(link.Url);
                if (imageControl != null)
                {
                    imagePanel.Children.Add(imageControl);
                }
            }
            else
            {
                var linkText = new System.Text.StringBuilder();
                foreach (var child in link)
                {
                    if (child is LiteralInline lit)
                        linkText.Append(lit.Content.ToString());
                }

                var displayText = linkText.Length > 0 ? linkText.ToString() : link.Url;
                var url = NormalizeRouteUrl(link.Url);
                var hyperlink = CreateHyperlink(url, displayText, parentTextBlock);

                if (segments.Count == 0 || segments[segments.Count - 1].Type != ParagraphSegmentType.Text)
                {
                    segments.Add(new ParagraphSegment { Type = ParagraphSegmentType.Text });
                }
                segments[segments.Count - 1].Inlines!.Add(hyperlink);
            }
        }
        else if (inline is LineBreakInline)
        {
            if (segments.Count == 0 || segments[segments.Count - 1].Type != ParagraphSegmentType.Text)
            {
                segments.Add(new ParagraphSegment { Type = ParagraphSegmentType.Text });
            }
            segments[segments.Count - 1].Inlines!.Add(new LineBreak());
        }
        else if (inline is ContainerInline container)
        {
            var child = container.FirstChild;
            while (child != null)
            {
                if (child is HtmlInline htmlChild && TryGetSpanStyle(htmlChild, out string styleText))
                {
                    var needsBorder = styleText.Contains("padding") ||
                                     styleText.Contains("border") ||
                                     styleText.Contains("border-radius") ||
                                     styleText.Contains("margin") ||
                                     styleText.Contains("cursor:pointer") ||
                                     styleText.Contains("letter-spacing");

                    var segment = new ParagraphSegment
                    {
                        Type = needsBorder ? ParagraphSegmentType.BlockStyledSpan : ParagraphSegmentType.InlineStyledSpan,
                        StyleText = styleText
                    };

                    child = child.NextSibling;
                    while (child != null && !(child is HtmlInline closing && IsSpanClosingTag(closing)))
                    {
                        var childSegments = new List<ParagraphSegment>();
                        CollectParagraphSegments(child, childSegments, imagePanel, parentTextBlock);
                        foreach (var childSegment in childSegments)
                        {
                            if (childSegment.Type == ParagraphSegmentType.Text)
                            {
                                foreach (var item in childSegment.Inlines!)
                                {
                                    segment.Inlines!.Add(item);
                                }
                            }
                            else
                            {
                                segments.Add(childSegment);
                            }
                        }
                        child = child.NextSibling;
                    }

                    segments.Add(segment);
                    if (child != null) child = child.NextSibling;
                }
                else if (child is HtmlInline brChild)
                {
                    if (brChild.Tag.StartsWith("<br", StringComparison.OrdinalIgnoreCase))
                    {
                        if (segments.Count == 0 || segments[segments.Count - 1].Type != ParagraphSegmentType.Text)
                        {
                            segments.Add(new ParagraphSegment { Type = ParagraphSegmentType.Text });
                        }
                        segments[segments.Count - 1].Inlines!.Add(new LineBreak());
                    }
                    child = child.NextSibling;
                }
                else
                {
                    CollectParagraphSegments(child, segments, imagePanel, parentTextBlock);
                    child = child.NextSibling;
                }
            }
        }
        else if (inline is HtmlInline)
        {
            // Skip standalone HTML tags
        }
        else
        {
            if (segments.Count == 0 || segments[segments.Count - 1].Type != ParagraphSegmentType.Text)
            {
                segments.Add(new ParagraphSegment { Type = ParagraphSegmentType.Text });
            }
            segments[segments.Count - 1].Inlines!.Add(new Run { Text = inline.ToString() });
        }
    }

    private Control? CreateImageControl(string url)
    {
        var image = new Image
        {
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 4, 0, 4)
        };

        var errorPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
            Margin = new Thickness(16)
        };

        var errorText = new TextBlock
        {
            Text = "加载失败，轻触屏幕",
            FontSize = 13,
            Foreground = Brushes.Red,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        errorPanel.Children.Add(errorText);

        var errorDetailText = new TextBlock
        {
            Text = "",
            FontSize = 11,
            Foreground = Brushes.Gray,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 300
        };
        errorPanel.Children.Add(errorDetailText);

        var retryButton = new Button
        {
            Content = "重新刷新",
            HorizontalAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(12, 6),
            FontSize = 12
        };
        errorPanel.Children.Add(retryButton);

        var grid = new Grid();
        grid.Children.Add(image);
        grid.Children.Add(errorPanel);

        var container = new Border
        {
            Child = grid,
            HorizontalAlignment = HorizontalAlignment.Center,
            Width = 0
        };

        // 图片宽度跟随父级（视口）宽度动态缩放，窗口缩放时自动调整
        ResponsiveImageHelper.MakeWidthFollowAncestor(container, 0.8, applyAsMax: false);

        if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            async void RetryHandler(object? sender, RoutedEventArgs args)
            {
                retryButton.IsEnabled = false;
                retryButton.Content = "加载中...";
                errorPanel.IsVisible = false;
                errorDetailText.Text = "";
                await LoadRemoteImageWithRetry(url, image, errorPanel, errorDetailText, retryButton);
            }

            retryButton.Click += RetryHandler;
            LoadRemoteImageWithRetry(url, image, errorPanel, errorDetailText, retryButton);
        }
        else
        {
            string localPath = ResolveLocalPath(url);

            // avares 资源依赖 UI 线程的 AssetLoader，保持在 UI 线程；失败则展示错误占位。
            void TryAvaresOrShowError()
            {
                var loaded = false;
                try
                {
                    var avaresUri = BuildAvaresUri(url);
                    using var assetStream = Avalonia.Platform.AssetLoader.Open(new Uri(avaresUri));
                    var bitmap = new Avalonia.Media.Imaging.Bitmap(assetStream);
                    image.Source = bitmap;
                    loaded = true;
                }
                catch
                {
                }

                if (!loaded)
                {
                    retryButton.IsVisible = false;
                    errorDetailText.Text = $"加载失败，轻触屏幕: {url}";
                    errorPanel.IsVisible = true;
                }
            }

            if (!string.IsNullOrEmpty(localPath) && File.Exists(localPath))
            {
                // 本地大图在后台线程解码，避免阻塞 UI；解码失败再回退 avares。
                _ = LoadLocalImageThenFallbackAsync(localPath, url, image, TryAvaresOrShowError);
            }
            else
            {
                TryAvaresOrShowError();
            }
        }

        return container;
    }

    private async Task LoadRemoteImageWithRetry(string url, Image imageControl, StackPanel errorPanel, TextBlock errorDetailText, Button retryButton)
    {
        try
        {
            var fileName = Path.GetFileName(new Uri(url).AbsolutePath);
            var cacheDir = Path.Combine(AppContext.BaseDirectory, "Assets", "Images");
            var cachePath = Path.Combine(cacheDir, fileName);

            if (File.Exists(cachePath))
            {
                // 全尺寸解码放到后台线程，避免卡 UI。
                var cached = await Task.Run(() => new Avalonia.Media.Imaging.Bitmap(cachePath)).ConfigureAwait(false);
                Avalonia.Threading.Dispatcher.UIThread.Post(() => imageControl.Source = cached);
                return;
            }

            using var response = await SharedHttpClient.GetAsync(url);
            response.EnsureSuccessStatusCode();

            var bytes = await response.Content.ReadAsByteArrayAsync();

            var bitmap2 = await DecodeBytesAsync(bytes).ConfigureAwait(false);
            if (bitmap2 != null)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() => imageControl.Source = bitmap2);
            }

            await Task.Run(() =>
            {
                Directory.CreateDirectory(cacheDir);
                var tempPath = Path.Combine(cacheDir, Guid.NewGuid().ToString() + ".tmp");
                File.WriteAllBytes(tempPath, bytes);
                if (File.Exists(cachePath))
                    File.Delete(cachePath);
                File.Move(tempPath, cachePath);
            });
        }
        catch (Exception ex)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                imageControl.Source = null;
                errorDetailText.Text = $"URL: {url}\n错误: {ex.GetType().Name}: {ex.Message}";
                errorPanel.IsVisible = true;
                retryButton.IsEnabled = true;
                retryButton.Content = "重新刷新";
            });
        }
    }

    // 所有网络图片共享一个 HttpClient，避免“每图新建 HttpClient → socket 耗尽/无法复用连接”。
    private static readonly HttpClient SharedHttpClient = new()
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    // 全尺寸位图解码放到线程池（文件/内存流都不依赖 UI 线程），完成后再回 UI 线程赋值。
    private static async Task<Avalonia.Media.Imaging.Bitmap?> DecodeBytesAsync(byte[] bytes)
    {
        try
        {
            return await Task.Run(() =>
            {
                using var ms = new MemoryStream(bytes);
                return new Avalonia.Media.Imaging.Bitmap(ms);
            }).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    // 本地文件全尺寸解码后台化；解码失败再回退到 avares（avares 依赖 UI 线程的 AssetLoader，保持原逻辑）。
    private async Task LoadLocalImageThenFallbackAsync(string localPath, string url, Image image, Action fallback)
    {
        Avalonia.Media.Imaging.Bitmap? bitmap = null;
        try
        {
            bitmap = await Task.Run(() =>
            {
                using var stream = File.OpenRead(localPath);
                return new Avalonia.Media.Imaging.Bitmap(stream);
            }).ConfigureAwait(false);
        }
        catch
        {
        }

        if (bitmap != null)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => image.Source = bitmap);
            return;
        }

        Avalonia.Threading.Dispatcher.UIThread.Post(fallback);
    }

    private IEnumerable<(string? Text, bool IsLineBreak)> SplitTextWithBr(string text)
    {
        var matches = Regex.Matches(text, @"<br\s*/?>", RegexOptions.IgnoreCase);
        if (matches.Count == 0)
        {
            yield return (text, false);
            yield break;
        }

        int lastPos = 0;
        foreach (Match match in matches)
        {
            if (match.Index > lastPos)
                yield return (text.Substring(lastPos, match.Index - lastPos), false);
            yield return (null, true);
            lastPos = match.Index + match.Length;
        }
        if (lastPos < text.Length)
            yield return (text.Substring(lastPos), false);
    }

    private IEnumerable<Avalonia.Controls.Documents.Inline> ConvertInline(Markdig.Syntax.Inlines.Inline inline, TextBlock? parentTextBlock = null)
    {
        if (inline is LiteralInline literal)
        {
            var text = literal.Content.ToString();
            var parts = SplitInline(text);
            foreach (var part in parts)
            {
                if (part is string textPart && textPart.Length > 0)
                {
                    // 按 <br> 拆分文本，支持强制换行（不受 hide 等语法的单行限制）
                    foreach (var (brText, isBr) in SplitTextWithBr(textPart))
                    {
                        if (isBr)
                            yield return new LineBreak();
                        else if (!string.IsNullOrEmpty(brText))
                            yield return new Run { Text = brText };
                    }
                }
                else if (part is InlinePlaceholder placeholder)
                {
                    Control control = placeholder.Type switch
                    {
                        InlinePlaceholderType.Loading => ConvertLoading(placeholder.Id),
                        InlinePlaceholderType.Hide => ConvertHide(placeholder.Id),
                        InlinePlaceholderType.Img => ConvertImg(placeholder.Id, isInline: true),
                        _ => new Border()
                    };
                    yield return new InlineUIContainer(control);
                }
            }
        }
        else if (inline is HtmlInline htmlInline)
        {
            // 处理 Markdig 解析为 HtmlInline 的 <br> 标签
            if (htmlInline.Tag.StartsWith("<br", StringComparison.OrdinalIgnoreCase))
            {
                yield return new LineBreak();
            }
        }
        else if (inline is EmphasisInline emphasis)
        {
            Span? styleSpan = null;
            if (emphasis.DelimiterChar == '*')
            {
                if (emphasis.DelimiterCount == 2)
                {
                    styleSpan = new Span { FontWeight = FontWeight.Bold };
                }
                else
                {
                    styleSpan = new Span { FontStyle = FontStyle.Italic };
                }
            }
            else if (emphasis.DelimiterChar == '~')
            {
                styleSpan = new Span { TextDecorations = CreateStrikethroughDecoration() };
            }

            foreach (var child in emphasis)
            {
                foreach (var inlineChild in ConvertInline(child, parentTextBlock))
                {
                    if (styleSpan != null)
                    {
                        if (inlineChild is Span hyperlink && _hyperlinkSpanMap!.ContainsKey(hyperlink))
                            ApplyParentDecorationsToHyperlink(styleSpan, hyperlink);
                        styleSpan.Inlines.Add(inlineChild);
                    }
                    else
                    {
                        yield return inlineChild;
                    }
                }
            }

            if (styleSpan != null)
            {
                yield return styleSpan;
            }
        }
        else if (inline is Markdig.Syntax.Inlines.CodeInline code)
        {
            var codeText = code.Content.ToString();
            var isUrl = codeText.StartsWith("http://") || codeText.StartsWith("https://") || codeText.StartsWith("route:");
            
            if (isUrl)
            {
                var url = NormalizeRouteUrl(codeText);
                var hyperlink = CreateHyperlink(url, codeText, parentTextBlock);
                yield return hyperlink;
            }
            else
            {
                var isDark = ThemeHelper.IsDarkTheme();
                var codeSpan = new Span
                {
                    Background = isDark ? new SolidColorBrush(Color.Parse("#3c3c3c")) : new SolidColorBrush(Color.Parse("#f0f0f0")),
                    FontFamily = new FontFamily("Consolas, Courier New, monospace"),
                    FontSize = 13
                };
                codeSpan.Inlines.Add(new Run { Text = " " + codeText + " " });
                yield return codeSpan;
            }
        }
        else if (inline is LinkInline link)
        {
            if (link.IsImage)
            {
                var imageControl = CreateInlineImage(link.Url);
                if (imageControl != null)
                {
                    yield return imageControl;
                }
                else
                {
                    yield return new Run { Text = $"[图片: {link.Url}]" };
                }
            }
            else
            {
                var linkText = new System.Text.StringBuilder();
                foreach (var child in link)
                {
                    if (child is LiteralInline lit)
                        linkText.Append(lit.Content.ToString());
                }

                var displayText = linkText.Length > 0 ? linkText.ToString() : link.Url;
                var url = NormalizeRouteUrl(link.Url);
                var hyperlink = CreateHyperlink(url, displayText, parentTextBlock);
                yield return hyperlink;
            }
        }
        else if (inline is LineBreakInline)
        {
            yield return new LineBreak();
        }
        else if (inline is ContainerInline container)
        {
            var child = container.FirstChild;
            while (child != null)
            {
                if (child is HtmlInline htmlChild && TryGetSpanStyle(htmlChild, out string styleText))
                {
                    var styledSpan = new Span();
                    ApplySpanStyle(styledSpan, styleText);
                    child = child.NextSibling;
                    while (child != null && !(child is HtmlInline closing && IsSpanClosingTag(closing)))
                    {
                        foreach (var innerChild in ConvertInline(child, parentTextBlock))
                        {
                            if (innerChild is Span hyperlink && _hyperlinkSpanMap!.ContainsKey(hyperlink))
                                ApplyParentDecorationsToHyperlink(styledSpan, hyperlink);
                            styledSpan.Inlines.Add(innerChild);
                        }
                        child = child.NextSibling;
                    }
                    yield return styledSpan;
                    if (child != null) child = child.NextSibling;
                }
                else if (child is HtmlInline brChild)
                {
                    if (brChild.Tag.StartsWith("<br", StringComparison.OrdinalIgnoreCase))
                    {
                        yield return new LineBreak();
                    }
                    child = child.NextSibling;
                }
                else
                {
                    foreach (var inlineChild in ConvertInline(child, parentTextBlock))
                    {
                        yield return inlineChild;
                    }
                    child = child.NextSibling;
                }
            }
        }
        else if (inline is HtmlInline)
        {
            // Skip standalone HTML tags
        }
        else
        {
            yield return new Run { Text = $"[{inline.GetType().Name}]" };
        }
    }

    private static bool TryGetSpanStyle(HtmlInline htmlInline, out string styleText)
    {
        styleText = "";
        var tag = htmlInline.Tag;
        if (tag == null || !tag.StartsWith("<span", StringComparison.OrdinalIgnoreCase))
            return false;
        
        // 先尝试匹配双引号包围的style值（内部可以包含单引号）
        var doubleQuoteMatch = Regex.Match(tag, @"style\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase);
        if (doubleQuoteMatch.Success)
        {
            styleText = doubleQuoteMatch.Groups[1].Value;
            return true;
        }
        
        // 再尝试匹配单引号包围的style值（内部可以包含双引号）
        var singleQuoteMatch = Regex.Match(tag, @"style\s*=\s*'([^']*)'", RegexOptions.IgnoreCase);
        if (singleQuoteMatch.Success)
        {
            styleText = singleQuoteMatch.Groups[1].Value;
            return true;
        }
        
        // 如果没有找到style属性，仍然返回true（styleText为空），确保内容被处理
        return true;
    }

    private static bool IsSpanClosingTag(HtmlInline htmlInline)
    {
        var tag = htmlInline.Tag;
        return tag != null && tag.Trim().Equals("</span>", StringComparison.OrdinalIgnoreCase);
    }

    private static void ApplySpanStyle(Span span, string styleText)
    {
        if (string.IsNullOrWhiteSpace(styleText)) return;
        var properties = styleText.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var prop in properties)
        {
            var colonIndex = prop.IndexOf(':');
            if (colonIndex < 0) continue;
            var name = prop.Substring(0, colonIndex).Trim().ToLowerInvariant();
            var value = prop.Substring(colonIndex + 1).Trim();
            switch (name)
            {
                case "color":
                    try { span.Foreground = new SolidColorBrush(Color.Parse(value)); } catch { }
                    break;
                case "font-size":
                    if (TryParsePixelValue(value, out double fontSize))
                        span.FontSize = fontSize;
                    break;
                case "font-weight":
                    span.FontWeight = ParseFontWeight(value);
                    break;
                case "font-family":
                    // 移除引号并清理字体名
                    var cleanedFontFamily = value.Replace("'", "").Replace("\"", "").Trim();
                    span.FontFamily = new FontFamily(cleanedFontFamily);
                    break;
                case "font-style":
                    if (value.Equals("italic", StringComparison.OrdinalIgnoreCase))
                        span.FontStyle = FontStyle.Italic;
                    else if (value.Equals("normal", StringComparison.OrdinalIgnoreCase))
                        span.FontStyle = FontStyle.Normal;
                    break;
                case "text-decoration":
                    var decorationValue = value.Trim().ToLowerInvariant();
                    if (decorationValue.Contains("underline"))
                    {
                        var parts = decorationValue.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        var styleType = parts.Length > 1 ? parts[1] : "single";
                        span.TextDecorations = CreateUnderlineDecoration(styleType);
                    }
                    else if (decorationValue.Contains("line-through"))
                    {
                        span.TextDecorations = CreateStrikethroughDecoration();
                    }
                    else if (decorationValue.Contains("overline"))
                    {
                        span.TextDecorations = TextDecorations.Overline;
                    }
                    break;
                case "background-color":
                case "background":
                    try { span.Background = new SolidColorBrush(Color.Parse(value)); } catch { }
                    break;
            }
        }
    }

    private static TextDecorationCollection CreateUnderlineDecoration(string style)
    {
        switch (style)
        {
            case "wave":
                var waveDecoration = new TextDecoration
                {
                    Location = TextDecorationLocation.Underline,
                    StrokeDashArray = new AvaloniaList<double> { 1.5, 1.0 },
                    StrokeDashOffset = 0,
                    StrokeLineCap = PenLineCap.Round
                };
                var waveCollection = new TextDecorationCollection();
                waveCollection.Add(waveDecoration);
                return waveCollection;

            case "double":
                var doubleCollection = new TextDecorationCollection();
                doubleCollection.Add(new TextDecoration
                {
                    Location = TextDecorationLocation.Underline,
                    StrokeThickness = 1
                });
                doubleCollection.Add(new TextDecoration
                {
                    Location = TextDecorationLocation.Underline,
                    StrokeThickness = 1,
                    StrokeOffset = 3,
                    StrokeOffsetUnit = TextDecorationUnit.FontRecommended
                });
                return doubleCollection;

            default:
                return TextDecorations.Underline;
        }
    }

    private static TextDecorationCollection CreateStrikethroughDecoration()
    {
        var decoration = new TextDecoration
        {
            Location = TextDecorationLocation.Strikethrough,
            StrokeThickness = 2.5,
            StrokeThicknessUnit = TextDecorationUnit.Pixel
        };
        var collection = new TextDecorationCollection();
        collection.Add(decoration);
        return collection;
    }

    private static Thickness ParseThickness(string value)
    {
        try
        {
            var values = value.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
            double[] parsed = new double[4];
            for (int i = 0; i < values.Length && i < 4; i++)
            {
                if (TryParsePixelValue(values[i], out parsed[i]))
                    continue;
                parsed[i] = 0;
            }

            if (values.Length == 1)
                return new Thickness(parsed[0]);
            else if (values.Length == 2)
                return new Thickness(parsed[0], parsed[1], parsed[0], parsed[1]);
            else if (values.Length == 3)
                return new Thickness(parsed[0], parsed[1], parsed[2], parsed[1]);
            else
                return new Thickness(parsed[0], parsed[1], parsed[2], parsed[3]);
        }
        catch
        {
            return new Thickness(0);
        }
    }

    private static void ParseBorderStyle(string styleText, Border border)
    {
        if (string.IsNullOrWhiteSpace(styleText)) return;
        var properties = styleText.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var prop in properties)
        {
            var colonIndex = prop.IndexOf(':');
            if (colonIndex < 0) continue;
            var name = prop.Substring(0, colonIndex).Trim().ToLowerInvariant();
            var value = prop.Substring(colonIndex + 1).Trim();
            switch (name)
            {
                case "padding":
                    border.Padding = ParseThickness(value);
                    break;
                case "margin":
                    border.Margin = ParseThickness(value);
                    break;
                case "border":
                    var borderParts = value.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (borderParts.Length >= 3)
                    {
                        if (TryParsePixelValue(borderParts[0], out double borderWidth))
                            border.BorderThickness = new Thickness(borderWidth);
                        try { border.BorderBrush = new SolidColorBrush(Color.Parse(borderParts[2])); } catch { }
                    }
                    break;
                case "border-radius":
                    if (TryParsePixelValue(value, out double borderRadius))
                        border.CornerRadius = new CornerRadius(borderRadius);
                    break;
                case "background-color":
                case "background":
                    try { border.Background = new SolidColorBrush(Color.Parse(value)); } catch { }
                    break;
            }
        }
    }

    private static bool TryParsePixelValue(string value, out double result)
    {
        result = 0;
        var v = value.Trim().ToLowerInvariant();
        if (v.EndsWith("px"))
            v = v.Substring(0, v.Length - 2).Trim();
        return double.TryParse(v, out result);
    }

    private static FontWeight ParseFontWeight(string value)
    {
        if (value.Equals("bold", StringComparison.OrdinalIgnoreCase))
            return FontWeight.Bold;
        if (value.Equals("normal", StringComparison.OrdinalIgnoreCase))
            return FontWeight.Normal;
        if (int.TryParse(value, out int num))
            return (FontWeight)Math.Clamp(num, 100, 900);
        return FontWeight.Normal;
    }

    private void OpenLink(string url)
    {
        try
        {
            if (url.StartsWith("route:", StringComparison.OrdinalIgnoreCase))
            {
                var routePath = url.Substring("route:".Length);
                NavigateSlideTo(routePath);
            }
            else
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                };
                System.Diagnostics.Process.Start(psi);
            }
        }
        catch
        {
        }
    }

    private Control ConvertCodeBlock(CodeBlock code)
    {
        var isDark = ThemeHelper.IsDarkTheme();
        var border = new Border
        {
            Background = isDark ? new SolidColorBrush(Color.Parse("#2d2d2d")) : new SolidColorBrush(Color.Parse("#f4f4f4")),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 4, 0, 4)
        };

        var textBlock = new TextBlock
        {
            Text = code.Lines.ToString(),
            FontSize = 12,
            Foreground = ThemeHelper.GetTextBrush(),
            FontFamily = new FontFamily("Consolas, Courier New, monospace"),
            TextWrapping = TextWrapping.NoWrap,
            Padding = new Thickness(0)
        };

        var scrollViewer = new ScrollViewer
        {
            Content = textBlock,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        border.Child = scrollViewer;
        return border;
    }

    private enum AlertType
    {
        None,
        Tip,
        Note,
        Important,
        Warning,
        Caution,
        Custom
    }

    private enum InfoBarType
    {
        Info,
        Warning,
        Error
    }

    private class InfoBarData
    {
        public InfoBarType Type { get; set; }
        public bool Closable { get; set; }
        public string Content { get; set; } = "";
    }

    private class ImgData
    {
        public string Src { get; set; } = "";
        public string Width { get; set; } = "";
        public string Height { get; set; } = "auto";
        public string Title { get; set; } = "";
        public string Alt { get; set; } = "";
    }

    private class HideData
    {
        public int ClickTime { get; set; }
        public int Count { get; set; }
        public string Content { get; set; } = "";
        public string? DetectedColor { get; set; }
    }

    private class LoadingData
    {
        public double Size { get; set; }
        public string? Color { get; set; }
    }

    private (AlertType Type, string CustomTitle) DetectAlertType(QuoteBlock quote)
    {
        foreach (var block in quote)
        {
            if (block is ParagraphBlock paragraph)
            {
                var text = ExtractParagraphText(paragraph);
                var specificMatch = Regex.Match(text, @"^\[!(tip|note|important|warning|caution)\]", RegexOptions.IgnoreCase);
                if (specificMatch.Success)
                {
                    return specificMatch.Groups[1].Value.ToLowerInvariant() switch
                    {
                        "tip" => (AlertType.Tip, ""),
                        "note" => (AlertType.Note, ""),
                        "important" => (AlertType.Important, ""),
                        "warning" => (AlertType.Warning, ""),
                        "caution" => (AlertType.Caution, ""),
                        _ => (AlertType.None, "")
                    };
                }
                
                var customMatch = Regex.Match(text, @"^\[([^\]!]+)\]", RegexOptions.IgnoreCase);
                if (customMatch.Success)
                {
                    return (AlertType.Custom, customMatch.Groups[1].Value.Trim());
                }
                
                break;
            }
        }
        return (AlertType.None, "");
    }

    private ParagraphBlock? StripAlertMarker(ParagraphBlock paragraph, AlertType alertType)
    {
        var text = ExtractParagraphText(paragraph);
        var specificMatch = Regex.Match(text, @"^\[!(tip|note|important|warning|caution)\]\s*", RegexOptions.IgnoreCase);
        var customMatch = Regex.Match(text, @"^\[[^\]!]+\]\s*", RegexOptions.IgnoreCase);
        
        var match = specificMatch.Success ? specificMatch : (customMatch.Success ? customMatch : null);
        
        if (match == null)
        {
            return paragraph;
        }

        var markerLength = match.Value.Length;
        
        var remainingText = text.Substring(markerLength).Trim();
        if (string.IsNullOrWhiteSpace(remainingText))
        {
            return null;
        }
        
        var newParagraph = new ParagraphBlock(paragraph.Parser);
        var container = new ContainerInline();
        container.AppendChild(new LiteralInline(remainingText));
        newParagraph.Inline = container;
        return newParagraph;
    }

    private Control ConvertAlertBlock(QuoteBlock quote, AlertType alertType, string customTitle = "")
    {
        var isDark = ThemeHelper.IsDarkTheme();
        
        IBrush borderColor, titleColor, bgColor;
        switch (alertType)
        {
            case AlertType.Tip:
                borderColor = new SolidColorBrush(Color.Parse(isDark ? "#00B368" : "#007D4B"));
                titleColor = new SolidColorBrush(Color.Parse(isDark ? "#67E8A4" : "#005A36"));
                bgColor = new SolidColorBrush(Color.Parse(isDark ? "#0D2A1C" : "#F0FAF5"));
                break;
            case AlertType.Note:
                borderColor = new SolidColorBrush(Color.Parse(isDark ? "#3B82F6" : "#1D4ED8"));
                titleColor = new SolidColorBrush(Color.Parse(isDark ? "#60A5FA" : "#1E40AF"));
                bgColor = new SolidColorBrush(Color.Parse(isDark ? "#0E1F3D" : "#EFF6FF"));
                break;
            case AlertType.Important:
                borderColor = new SolidColorBrush(Color.Parse(isDark ? "#A855F7" : "#7E22CE"));
                titleColor = new SolidColorBrush(Color.Parse(isDark ? "#C084FC" : "#6B21A8"));
                bgColor = new SolidColorBrush(Color.Parse(isDark ? "#2A0F3D" : "#FAF5FF"));
                break;
            case AlertType.Warning:
                borderColor = ThemeHelper.GetOrangeBrush();
                titleColor = ThemeHelper.GetOrangeBrush();
                bgColor = new SolidColorBrush(Color.Parse(isDark ? "#332905" : "#FFFBEB"));
                break;
            case AlertType.Caution:
                borderColor = Brushes.Red;
                titleColor = Brushes.Red;
                bgColor = new SolidColorBrush(Color.Parse(isDark ? "#330505" : "#FEF2F2"));
                break;
            case AlertType.Custom:
                borderColor = new SolidColorBrush(Color.Parse(isDark ? "#9CA3AF" : "#6B7280"));
                titleColor = new SolidColorBrush(Color.Parse(isDark ? "#D1D5DB" : "#4B5563"));
                bgColor = new SolidColorBrush(Color.Parse(isDark ? "#1F2937" : "#F9FAFB"));
                break;
            default:
                borderColor = GetAccentBrush();
                titleColor = GetAccentBrush();
                bgColor = Brushes.Transparent;
                break;
        }

        var (icon, titleText) = alertType switch
        {
            AlertType.Tip => ("💡", "Tip"),
            AlertType.Note => ("📝", "Note"),
            AlertType.Important => ("⭐", "Important"),
            AlertType.Warning => ("⚠️", "Warning"),
            AlertType.Caution => ("❗", "Caution"),
            AlertType.Custom => ("", customTitle),
            _ => ("", "")
        };

        var grid = new Grid
        {
            Margin = new Thickness(0, 4, 0, 4)
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftBorder = new Border
        {
            Background = borderColor
        };
        Grid.SetColumn(leftBorder, 0);
        grid.Children.Add(leftBorder);

        var contentBorder = new Border
        {
            Background = bgColor,
            Padding = new Thickness(12, 8, 12, 8)
        };
        Grid.SetColumn(contentBorder, 1);

        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 4
        };

        var titlePanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };

        var iconText = new TextBlock
        {
            Text = icon,
            FontSize = 14
        };
        titlePanel.Children.Add(iconText);

        var titleTextBlock = new TextBlock
        {
            Text = titleText,
            FontSize = 14,
            FontWeight = FontWeight.Bold,
            Foreground = titleColor
        };
        titlePanel.Children.Add(titleTextBlock);

        panel.Children.Add(titlePanel);

        var isFirst = true;
        foreach (var block in quote)
        {
            if (block is ParagraphBlock paragraph && isFirst)
            {
                isFirst = false;
                var cleanedParagraph = StripAlertMarker(paragraph, alertType);
                if (cleanedParagraph != null)
                {
                    var element = ConvertParagraph(cleanedParagraph);
                    if (element != null)
                    {
                        panel.Children.Add(element);
                    }
                }
                continue;
            }

            isFirst = false;
            var blockElement = ConvertMarkdownBlock(block);
            if (blockElement != null)
            {
                panel.Children.Add(blockElement);
            }
        }

        contentBorder.Child = panel;
        grid.Children.Add(contentBorder);

        return grid;
    }

    private Control ConvertInfoBar(int index)
    {
        if (_infoBarData == null || !_infoBarData.TryGetValue(index, out var data))
            return new Border();

        var infoBar = FluentAvaloniaCompatibilityHelper.CreateInfoBar();

        object severityValue = data.Type switch
        {
            InfoBarType.Warning => FluentAvaloniaCompatibilityHelper.GetInfoBarSeverityWarning(),
            InfoBarType.Error => FluentAvaloniaCompatibilityHelper.GetInfoBarSeverityError(),
            _ => FluentAvaloniaCompatibilityHelper.GetInfoBarSeverityInformational()
        };

        FluentAvaloniaCompatibilityHelper.SetInfoBarProperty(infoBar, "Severity", severityValue);
        FluentAvaloniaCompatibilityHelper.SetInfoBarProperty(infoBar, "Message", data.Content);
        FluentAvaloniaCompatibilityHelper.SetInfoBarProperty(infoBar, "IsOpen", true);
        FluentAvaloniaCompatibilityHelper.SetInfoBarProperty(infoBar, "IsClosable", data.Closable);
        FluentAvaloniaCompatibilityHelper.SetInfoBarProperty(infoBar, "Margin", new Thickness(0, 8, 0, 8));

        return infoBar;
    }

    private Control ConvertHide(int index)
    {
        if (_hideData == null || !_hideData.TryGetValue(index, out var data))
            return new Border();

        // 确定背景色：如果内部有文本颜色语法，背景色与文本颜色一致；否则使用默认文本色
        IBrush backgroundBrush;
        if (!string.IsNullOrEmpty(data.DetectedColor))
        {
            try { backgroundBrush = new SolidColorBrush(Color.Parse(data.DetectedColor)); }
            catch { backgroundBrush = ThemeHelper.GetSubTextBrush(); }
        }
        else
        {
            backgroundBrush = ThemeHelper.GetSubTextBrush();
        }

        // 使用 StackPanel 作为容器，使图片等块级元素能正确应用宽度参数
        // 使用 Opacity=0 隐藏所有内容（文本+图片），点击揭示后设为1
        // IsHitTestVisible=false 防止隐藏状态下鼠标悬停仍展示 ToolTip（如图片 title）
        var innerPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(0),
            Opacity = 0,
            IsHitTestVisible = false
        };

        // 按内联占位符拆分内容：图片等块级元素单独渲染以正确应用宽度参数
        var innerPipeline = new Markdig.MarkdownPipelineBuilder()
            .UseEmphasisExtras()
            .Build();

        var parts = SplitInline(data.Content);
        bool hasContent = false;

        foreach (var part in parts)
        {
            if (part is string textPart && textPart.Length > 0)
            {
                textPart = Regex.Replace(textPart, @"^\s*<br\s*/?>\s*", "", RegexOptions.IgnoreCase);
                if (string.IsNullOrEmpty(textPart)) continue;

                var textDoc = Markdig.Markdown.Parse(textPart, innerPipeline);
                bool partRendered = false;
                foreach (var block in textDoc)
                {
                    if (block is ParagraphBlock paragraph && paragraph.Inline != null)
                    {
                        var textBlock = new TextBlock
                        {
                            FontSize = 14,
                            TextWrapping = TextWrapping.Wrap,
                            Foreground = backgroundBrush,
                            Margin = new Thickness(0)
                        };
                        foreach (var inline in ConvertInline(paragraph.Inline, textBlock))
                        {
                            textBlock.Inlines.Add(inline);
                        }
                        if (textBlock.Inlines.Count > 0)
                        {
                            innerPanel.Children.Add(textBlock);
                            AttachHyperlinkClickHandler(textBlock);
                            partRendered = true;
                        }
                    }
                }
                if (!partRendered)
                {
                    var fallbackBlock = new TextBlock
                    {
                        FontSize = 14,
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = backgroundBrush,
                        Margin = new Thickness(0)
                    };
                    fallbackBlock.Inlines.Add(new Run { Text = textPart });
                    innerPanel.Children.Add(fallbackBlock);
                }
                hasContent = true;
            }
            else if (part is InlinePlaceholder placeholder)
            {
                Control control = placeholder.Type switch
                {
                    InlinePlaceholderType.Img => ConvertImg(placeholder.Id, isInline: false),
                    InlinePlaceholderType.Hide => ConvertHide(placeholder.Id),
                    InlinePlaceholderType.Loading => ConvertLoading(placeholder.Id),
                    _ => new Border()
                };
                innerPanel.Children.Add(control);
                hasContent = true;
            }
        }

        if (!hasContent && !string.IsNullOrEmpty(data.Content))
        {
            var fallbackBlock = new TextBlock
            {
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
                Foreground = backgroundBrush,
                Margin = new Thickness(0)
            };
            fallbackBlock.Inlines.Add(new Run { Text = data.Content });
            innerPanel.Children.Add(fallbackBlock);
        }

        // 创建带隐藏背景的 Border
        var border = new Border
        {
            Background = backgroundBrush,
            Child = innerPanel,
            Padding = new Thickness(2, 0),
            CornerRadius = new CornerRadius(2),
            Cursor = new Cursor(StandardCursorType.Hand)
        };

        // 点击计数：在 clicktime 毫秒内点击 count 次后背景消失
        // 使用 handledEventsToo: true 确保点击图片（其容器会设置 e.Handled = true）时仍能触发取消隐藏
        var clickTimes = new List<DateTime>();
        EventHandler<PointerPressedEventArgs> pressedHandler = (s, e) =>
        {
            var now = DateTime.Now;
            clickTimes.Add(now);
            // 移除超出时间窗口的点击记录
            clickTimes.RemoveAll(t => (now - t).TotalMilliseconds > data.ClickTime);

            if (clickTimes.Count >= data.Count)
            {
                // 背景消失，展示所有内容（文本+图片）
                border.Background = Brushes.Transparent;
                innerPanel.Opacity = 1;
                innerPanel.IsHitTestVisible = true;
                border.Cursor = null;
                clickTimes.Clear();
            }
            e.Handled = true;
        };
        border.AddHandler(InputElement.PointerPressedEvent, pressedHandler, RoutingStrategies.Bubble, true);

        // 阻止 PointerReleased 冒泡到外层 TextBlock 的超链接处理器
        border.AddHandler(InputElement.PointerReleasedEvent, (s, e) => e.Handled = true, RoutingStrategies.Bubble, true);

        // 不保存消失状态：重进页面时控件会重新创建，自动恢复隐藏状态
        return border;
    }

    private Control ConvertLoading(int index)
    {
        if (_loadingData == null || !_loadingData.TryGetValue(index, out var data))
            return new Border();

        var size = data.Size;
        var center = size / 2.0;
        // FA3 比例：80x80视觉中圆弧半径30，描边宽度4
        var radius = 3.0 * size / 8.0;
        var strokeWidth = size / 20.0;

        // 确定描边颜色：优先使用 color 属性，否则使用默认文本色
        IBrush strokeBrush;
        if (!string.IsNullOrEmpty(data.Color))
        {
            try { strokeBrush = new SolidColorBrush(Color.Parse(data.Color)); }
            catch { strokeBrush = ThemeHelper.GetSubTextBrush(); }
        }
        else
        {
            strokeBrush = ThemeHelper.GetSubTextBrush();
        }

        var path = new Avalonia.Controls.Shapes.Path
        {
            Stroke = strokeBrush,
            StrokeThickness = strokeWidth,
            StrokeLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Width = size,
            Height = size
        };

        // 完全按照 FA3 FAProgressRingAnimatedVisual 的动画算法实现
        // 周期2秒，3圈旋转（1080°），弧长在0°→180°→180°→0°之间变化
        var startTime = DateTime.Now;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };

        timer.Tick += (s, e) =>
        {
            var elapsed = (DateTime.Now - startTime).TotalSeconds;
            var duration = 2.0; // FA3: _duration = 2
            var seconds = elapsed % duration;
            var progress = seconds / duration;

            // 弧长（扫过角度）算法 - 与 FA3 一致
            // 0%-25%: 0°→180°, 25%-75%: 180°, 75%-100%: 180°→0°
            double sweepSize;
            if (progress < 0.25)
                sweepSize = 180.0 * (progress / 0.25);
            else if (progress >= 0.75)
                sweepSize = 180.0 * ((1.0 - progress) / 0.25);
            else
                sweepSize = 180.0;

            var sweepSize2 = sweepSize / 2.0;

            // 旋转位置：3圈 = 1080°
            var position = 1080.0 * progress;

            // 起始角度：-90° + 旋转位置 - 弧长一半（与 FA3 AddArc 一致）
            var startAngle = -90.0 + position - sweepSize2;
            var sweepAngle = sweepSize;

            if (sweepAngle < 0.5)
            {
                path.Data = null;
                return;
            }

            var startRad = startAngle * Math.PI / 180.0;
            var endRad = (startAngle + sweepAngle) * Math.PI / 180.0;

            var startX = center + radius * Math.Cos(startRad);
            var startY = center + radius * Math.Sin(startRad);
            var endX = center + radius * Math.Cos(endRad);
            var endY = center + radius * Math.Sin(endRad);

            var largeArc = sweepAngle > 180.0 ? 1 : 0;
            var pathData = string.Format(CultureInfo.InvariantCulture,
                "M {0},{1} A {2},{2} 0 {3} 1 {4},{5}",
                startX, startY, radius, largeArc, endX, endY);
            path.Data = StreamGeometry.Parse(pathData);
        };

        path.AttachedToVisualTree += (s, e) => timer.Start();
        path.DetachedFromVisualTree += (s, e) => timer.Stop();

        // 使用 Border 包装 Path，确保尺寸测量正确
        var wrapper = new Border
        {
            Width = size,
            Height = size,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = path
        };

        // 防止点击 loading 控件时事件冒泡到外层 TextBlock 触发超链接"扩散"
        wrapper.PointerPressed += (s, e) => e.Handled = true;
        wrapper.PointerReleased += (s, e) => e.Handled = true;

        return wrapper;
    }

    private Control ConvertImg(int index, bool isInline = false)
    {
        if (_imgData == null || !_imgData.TryGetValue(index, out var data))
            return new Border();

        var image = new Image
        {
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 4, 0, 4)
        };

        if (!string.IsNullOrEmpty(data.Title))
        {
            ToolTip.SetTip(image, data.Title);
        }

        var altText = string.IsNullOrEmpty(data.Alt) ? "加载失败，轻触屏幕" : data.Alt;

        var errorPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false,
            Margin = new Thickness(16)
        };

        var errorText = new TextBlock
        {
            Text = altText,
            FontSize = 13,
            Foreground = Brushes.Gray,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 300
        };
        errorPanel.Children.Add(errorText);

        var grid = new Grid();
        grid.Children.Add(image);
        grid.Children.Add(errorPanel);

        var container = new Border
        {
            Child = grid,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        // 防止点击 img 控件时事件冒泡到外层 TextBlock 触发超链接"扩散"
        container.PointerPressed += (s, e) => e.Handled = true;
        container.PointerReleased += (s, e) => e.Handled = true;

        if (isInline)
        {
            // 内联模式：不使用 Loaded 处理器（避免 InlineUIContainer 内布局循环导致死机）
            // 使用 MaxWidth/MaxHeight 而非 Width/Height，与 CreateInlineImage 一致
            // 这样 Image 在 Source 加载前后都能正确测量，InlineUIContainer 可自适应
            bool widthIsPercent = data.Width.EndsWith("%", StringComparison.Ordinal);
            double? parsedWidth = ParseSizeValue(data.Width, 800);
            double? parsedHeight = ParseSizeValue(data.Height, 600);

            if (parsedWidth.HasValue && !widthIsPercent)
            {
                image.MaxWidth = parsedWidth.Value;
            }
            else
            {
                // 未指定宽度或百分比宽度：随所在 TextBlock 宽度动态缩放（窗口缩放时自动调整）
                ResponsiveImageHelper.MakeInlineWidthFollowTextBlock(container, image, data.Width, 0.9);
            }

            if (parsedHeight.HasValue)
            {
                image.MaxHeight = parsedHeight.Value;
            }

            if (parsedWidth.HasValue && parsedHeight.HasValue && !widthIsPercent)
            {
                image.Stretch = Stretch.Fill;
            }
            else
            {
                image.Stretch = Stretch.Uniform;
            }

            // 内联模式不设置 container.Width，让 Border 自适应 Image 大小
            container.HorizontalAlignment = HorizontalAlignment.Left;

            ResolveAndLoadImage(data.Src, image, errorPanel);
        }
        else
        {
            // 块级模式：根据父级宽度计算尺寸，并随窗口缩放动态调整
            Control? widthSource = null;

            void ApplySize()
            {
                if (widthSource == null || widthSource.Bounds.Width <= 0) return;
                double viewportWidth = widthSource.Bounds.Width;
                double viewportHeight = widthSource.Bounds.Height;

                double? parsedWidth = ParseSizeValue(data.Width, viewportWidth);
                double? parsedHeight = ParseSizeValue(data.Height, viewportHeight);

                bool hasWidth = parsedWidth.HasValue;
                bool hasHeight = parsedHeight.HasValue;

                if (hasWidth)
                {
                    container.Width = parsedWidth.Value;
                    image.Width = parsedWidth.Value;
                }
                else
                {
                    container.Width = double.NaN;
                    image.Width = double.NaN;
                }

                if (hasHeight)
                {
                    container.Height = parsedHeight.Value;
                    image.Height = parsedHeight.Value;
                }
                else
                {
                    container.Height = double.NaN;
                    image.Height = double.NaN;
                }

                if (hasWidth && hasHeight)
                {
                    image.Stretch = Stretch.Fill;
                }
                else if (hasWidth || hasHeight)
                {
                    image.Stretch = Stretch.Uniform;
                }
                else
                {
                    image.Stretch = Stretch.Uniform;
                    image.MaxWidth = viewportWidth * 0.9;
                }
            }

            container.Loaded += (s, e) =>
            {
                // 向上遍历视觉树查找实际可用宽度
                // 直接父级（如 hide 内的 StackPanel）宽度由内容决定，需找到外层 TextBlock 获取页面宽度
                Control? fallback = null;
                var parent = container.GetVisualParent();
                while (parent != null)
                {
                    if (parent is Control c)
                    {
                        if (c.Bounds.Width > 0)
                        {
                            widthSource = c;
                            if (c is TextBlock) break;
                        }
                        else if (fallback == null)
                        {
                            fallback = c;
                        }
                    }
                    parent = parent.GetVisualParent();
                }
                if (widthSource == null) widthSource = fallback;
                if (widthSource == null) return;

                ApplySize();
                widthSource.SizeChanged += (_, _) => ApplySize();
                ResolveAndLoadImage(data.Src, image, errorPanel);
            };
        }

        return container;
    }

    private double? ParseSizeValue(string value, double viewportSize)
    {
        if (string.IsNullOrEmpty(value))
            return null;

        if (value.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return null;

        if (value.EndsWith("%", StringComparison.Ordinal))
        {
            if (double.TryParse(value.Substring(0, value.Length - 1), out double percent))
            {
                return viewportSize * percent / 100.0;
            }
            return null;
        }

        if (value.EndsWith("px", StringComparison.OrdinalIgnoreCase))
        {
            if (double.TryParse(value.Substring(0, value.Length - 2), out double px))
            {
                return px;
            }
            return null;
        }

        if (double.TryParse(value, out double plainValue))
        {
            return plainValue;
        }

        return null;
    }

    private async void ResolveAndLoadImage(string src, Image imageControl, StackPanel errorPanel)
    {
        try
        {
            string localPath = ResolveLocalPath(src);

            if (!string.IsNullOrEmpty(localPath) && File.Exists(localPath))
            {
                using var stream = File.OpenRead(localPath);
                var bitmap = new Avalonia.Media.Imaging.Bitmap(stream);
                imageControl.Source = bitmap;
                return;
            }

            try
            {
                var avaresUri = BuildAvaresUri(src);
                using var assetStream = Avalonia.Platform.AssetLoader.Open(new Uri(avaresUri));
                var bitmap = new Avalonia.Media.Imaging.Bitmap(assetStream);
                imageControl.Source = bitmap;
                return;
            }
            catch
            {
            }

            if (src.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                await LoadRemoteImgOnly(src, imageControl, errorPanel);
            }
            else
            {
                imageControl.Source = null;
                errorPanel.IsVisible = true;
            }
        }
        catch (Exception)
        {
            imageControl.Source = null;
            errorPanel.IsVisible = true;
        }
    }

    private async Task LoadRemoteImgOnly(string url, Image imageControl, StackPanel errorPanel)
    {
        try
        {
            var fileName = Path.GetFileName(new Uri(url).AbsolutePath);
            var cacheDir = Path.Combine(AppContext.BaseDirectory, "Assets", "Images");
            var cachePath = Path.Combine(cacheDir, fileName);

            if (File.Exists(cachePath))
            {
                var bitmap = await Task.Run(() => new Avalonia.Media.Imaging.Bitmap(cachePath)).ConfigureAwait(false);
                Avalonia.Threading.Dispatcher.UIThread.Post(() => imageControl.Source = bitmap);
                return;
            }

            using var response = await SharedHttpClient.GetAsync(url);
            response.EnsureSuccessStatusCode();

            var bytes = await response.Content.ReadAsByteArrayAsync();

            var bitmap2 = await DecodeBytesAsync(bytes).ConfigureAwait(false);
            if (bitmap2 != null)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() => imageControl.Source = bitmap2);
            }

            await Task.Run(() =>
            {
                Directory.CreateDirectory(cacheDir);
                var tempPath = Path.Combine(cacheDir, Guid.NewGuid().ToString() + ".tmp");
                File.WriteAllBytes(tempPath, bytes);
                if (File.Exists(cachePath))
                {
                    File.Delete(tempPath);
                }
                else
                {
                    File.Move(tempPath, cachePath);
                }
            });
        }
        catch (Exception)
        {
            imageControl.Source = null;
            errorPanel.IsVisible = true;
        }
    }

    private static string BuildAvaresUri(string url)
    {
        var assemblyName = System.Reflection.Assembly.GetExecutingAssembly().GetName().Name ?? "AdvancedTimeIsland";
        var cleanPath = url.Replace('\\', '/');
        if (cleanPath.StartsWith('/')) cleanPath = cleanPath.Substring(1);
        return $"avares://{assemblyName}/{cleanPath}";
    }

    private InlineUIContainer? CreateInlineImage(string url)
    {
        var image = new Image
        {
            Stretch = Stretch.Uniform,
            MaxWidth = 300,
            MaxHeight = 200,
            Margin = new Thickness(4, 4, 4, 4)
        };

        if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            // 异步加载网络图片（复用缓存逻辑），加载完成前 Image 为空白
            _ = LoadRemoteInlineImage(url, image);
            return new InlineUIContainer(image);
        }

        bool loaded = false;

        string localPath = ResolveLocalPath(url);
        if (!string.IsNullOrEmpty(localPath) && File.Exists(localPath))
        {
            try
            {
                using var stream = File.OpenRead(localPath);
                var bitmap = new Avalonia.Media.Imaging.Bitmap(stream);
                image.Source = bitmap;
                loaded = true;
            }
            catch { }
        }

        if (!loaded)
        {
            try
            {
                var avaresUri = BuildAvaresUri(url);
                using var assetStream = Avalonia.Platform.AssetLoader.Open(new Uri(avaresUri));
                var bitmap = new Avalonia.Media.Imaging.Bitmap(assetStream);
                image.Source = bitmap;
                loaded = true;
            }
            catch { }
        }

        if (!loaded)
            return null;

        return new InlineUIContainer(image);
    }

    private async Task LoadRemoteInlineImage(string url, Image imageControl)
    {
        try
        {
            var fileName = Path.GetFileName(new Uri(url).AbsolutePath);
            var cacheDir = Path.Combine(AppContext.BaseDirectory, "Assets", "Images");
            var cachePath = Path.Combine(cacheDir, fileName);

            if (File.Exists(cachePath))
            {
                var bitmap = await Task.Run(() => new Avalonia.Media.Imaging.Bitmap(cachePath)).ConfigureAwait(false);
                Avalonia.Threading.Dispatcher.UIThread.Post(() => imageControl.Source = bitmap);
                return;
            }

            using var response = await SharedHttpClient.GetAsync(url);
            response.EnsureSuccessStatusCode();

            var bytes = await response.Content.ReadAsByteArrayAsync();
            var bitmap2 = await DecodeBytesAsync(bytes).ConfigureAwait(false);
            if (bitmap2 != null)
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() => imageControl.Source = bitmap2);
            }

            await Task.Run(() =>
            {
                try
                {
                    Directory.CreateDirectory(cacheDir);
                    File.WriteAllBytes(cachePath, bytes);
                }
                catch { }
            });
        }
        catch { }
    }

    // 目录页约 190 个按钮、每个 2–4 次 File.Exists 同步磁盘探测；资源在运行期不变，缓存解析结果（含 null）。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> LocalPathCache = new();

    private string? ResolveLocalPath(string src)
    {
        if (src.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            return null;

        return LocalPathCache.GetOrAdd(src, key =>
        {
            try
            {
                var baseDir = AppContext.BaseDirectory;
                var assemblyLocation = System.Reflection.Assembly.GetExecutingAssembly().Location;
                var pluginDir = string.IsNullOrEmpty(assemblyLocation) ? baseDir : System.IO.Path.GetDirectoryName(assemblyLocation) ?? baseDir;

                var relativePath = key.Replace('/', Path.DirectorySeparatorChar);
                if (relativePath.StartsWith("Assets", StringComparison.OrdinalIgnoreCase))
                {
                    relativePath = relativePath.Substring("Assets".Length).TrimStart(Path.DirectorySeparatorChar);
                }

                var fullPath = Path.Combine(baseDir, "Assets", relativePath);
                if (File.Exists(fullPath))
                    return fullPath;

                var fullPathPlugin = Path.Combine(pluginDir, "Assets", relativePath);
                if (File.Exists(fullPathPlugin))
                    return fullPathPlugin;

                var fullPath2 = Path.Combine(baseDir, key);
                if (File.Exists(fullPath2))
                    return fullPath2;

                var fullPathPlugin2 = Path.Combine(pluginDir, key);
                if (File.Exists(fullPathPlugin2))
                    return fullPathPlugin2;

                return null;
            }
            catch
            {
                return null;
            }
        });
    }

    private Control ConvertQuoteBlock(QuoteBlock quote)
    {
        var (alertType, customTitle) = DetectAlertType(quote);
        if (alertType != AlertType.None)
        {
            return ConvertAlertBlock(quote, alertType, customTitle);
        }

        var isDark = ThemeHelper.IsDarkTheme();
        var leftBorderBrush = new SolidColorBrush(Color.Parse(isDark ? "#9CA3AF" : "#6B7280"));
        var bgBrush = new SolidColorBrush(Color.Parse(isDark ? "#1F2937" : "#F9FAFB"));

        var grid = new Grid
        {
            Margin = new Thickness(0, 4, 0, 4)
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftBorder = new Border
        {
            Background = leftBorderBrush
        };
        Grid.SetColumn(leftBorder, 0);
        grid.Children.Add(leftBorder);

        var contentBorder = new Border
        {
            Background = bgBrush,
            Padding = new Thickness(12, 8, 12, 8)
        };
        Grid.SetColumn(contentBorder, 1);

        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 4
        };

        foreach (var block in quote)
        {
            var element = ConvertMarkdownBlock(block);
            if (element != null)
            {
                panel.Children.Add(element);
            }
        }

        contentBorder.Child = panel;
        grid.Children.Add(contentBorder);

        return grid;
    }

    private Control ConvertListBlock(ListBlock list)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Margin = new Thickness(16, 4, 0, 4),
            Spacing = 4
        };

        foreach (var item in list)
        {
            if (item is ListItemBlock listItem)
            {
                var itemGrid = new Grid();
                itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
                itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var marker = new TextBlock
                {
                    Text = list.IsOrdered ? $"{listItem.Order}." : "•",
                    FontSize = 16,
                    Foreground = ThemeHelper.GetSubTextBrush(),
                    VerticalAlignment = VerticalAlignment.Top
                };
                Grid.SetColumn(marker, 0);

                var contentPanel = new StackPanel
                {
                    Orientation = Orientation.Vertical,
                    Spacing = 4,
                    Margin = new Thickness(8, 0, 0, 0)
                };

                foreach (var block in listItem)
                {
                    var element = ConvertMarkdownBlock(block);
                    if (element != null)
                    {
                        contentPanel.Children.Add(element);
                    }
                }
                Grid.SetColumn(contentPanel, 1);

                itemGrid.Children.Add(marker);
                itemGrid.Children.Add(contentPanel);
                panel.Children.Add(itemGrid);
            }
        }

        return panel;
    }

    private Control ConvertTableBlock(Markdig.Extensions.Tables.Table table)
    {
        var scrollViewer = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 4, 0, 4)
        };

        var border = new Border
        {
            BorderBrush = ThemeHelper.GetSeparatorBrush(),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(1)
        };

        // 整张表共用一套行列定义，保证各行的内部分割线严格对齐
        var tableGrid = new Grid();

        var columnCount = 0;
        foreach (var row in table)
        {
            if (row is Markdig.Extensions.Tables.TableRow tableRow)
            {
                columnCount = Math.Max(columnCount, tableRow.Count);
            }
        }

        for (int i = 0; i < columnCount; i++)
        {
            tableGrid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star),
                MinWidth = 72
            });
        }

        var rowIndex = 0;
        foreach (var row in table)
        {
            if (row is not Markdig.Extensions.Tables.TableRow tableRow)
            {
                continue;
            }

            tableGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            if (tableRow.IsHeader)
            {
                var headerBackground = new Border
                {
                    Background = ThemeHelper.GetLightBlueBrush(),
                    CornerRadius = new CornerRadius(3, 3, 0, 0)
                };
                Grid.SetRow(headerBackground, rowIndex);
                Grid.SetColumn(headerBackground, 0);
                Grid.SetColumnSpan(headerBackground, columnCount);
                tableGrid.Children.Add(headerBackground);
            }

            var cellIndex = 0;
            foreach (var cell in tableRow)
            {
                if (cell is not Markdig.Extensions.Tables.TableCell tableCell)
                {
                    continue;
                }

                var cellBorder = new Border
                {
                    BorderBrush = ThemeHelper.GetSeparatorBrush(),
                    // 内部线只画左侧与顶部，避免相邻单元格叠出双线
                    BorderThickness = new Thickness(cellIndex > 0 ? 1 : 0, rowIndex > 0 ? 1 : 0, 0, 0),
                    Padding = new Thickness(8, 6)
                };

                var cellContentPanel = new StackPanel
                {
                    Orientation = Orientation.Vertical,
                    Spacing = 2
                };

                foreach (var block in tableCell)
                {
                    var element = ConvertMarkdownBlock(block);
                    if (element != null)
                    {
                        if (element is TextBlock tb)
                        {
                            tb.TextWrapping = TextWrapping.Wrap;
                            if (tableRow.IsHeader)
                            {
                                tb.Foreground = Brushes.White;
                            }
                        }
                        cellContentPanel.Children.Add(element);
                    }
                }

                cellBorder.Child = cellContentPanel;
                Grid.SetRow(cellBorder, rowIndex);
                Grid.SetColumn(cellBorder, cellIndex);
                tableGrid.Children.Add(cellBorder);
                cellIndex++;
            }

            rowIndex++;
        }

        border.Child = tableGrid;
        scrollViewer.Content = border;
        return scrollViewer;
    }

    protected virtual void OnBackClick(object? sender, PointerPressedEventArgs e)
    {
        NavigateSlideBack();
    }

    protected void AddSection(StackPanel panel, string text, double fontSize, FontWeight fontWeight, IBrush foreground)
    {
        var textBlock = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = fontWeight,
            Foreground = foreground,
            TextWrapping = TextWrapping.Wrap
        };
        _sectionTextBlocks?.Add(textBlock);
        panel.Children.Add(textBlock);

        if (_collectTocHeadings && !string.IsNullOrWhiteSpace(text))
        {
            _tocHeadings.Add(new TocHeading
            {
                Target = textBlock,
                Title = text,
                Level = 1
            });
        }
    }

    protected void AddParagraph(StackPanel panel, string text)
    {
        var textBlock = new TextBlock
        {
            Text = text,
            FontSize = 14,
            Foreground = ThemeHelper.GetSubTextBrush(),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 4)
        };
        _paragraphTextBlocks?.Add(textBlock);
        panel.Children.Add(textBlock);
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();
        if (Application.Current != null)
        {
            Application.Current.ActualThemeVariantChanged += OnThemeVariantChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        StopTocJump();
        if (Application.Current != null)
        {
            Application.Current.ActualThemeVariantChanged -= OnThemeVariantChanged;
        }
    }

    private void OnThemeVariantChanged(object? sender, EventArgs e)
    {
        UpdateThemeColors();
    }

    protected virtual void UpdateThemeColors()
    {
        if (_contentBorder != null)
            _contentBorder.Background = ThemeHelper.GetHanfuBackgroundBrush();

        if (_backTextBlock != null)
            _backTextBlock.Foreground = GetAccentBrush();

        if (_paragraphTextBlocks != null)
        {
            foreach (var tb in _paragraphTextBlocks)
            {
                tb.Foreground = ThemeHelper.GetSubTextBrush();
            }
        }

        if (_sectionTextBlocks != null)
        {
            foreach (var tb in _sectionTextBlocks)
            {
                tb.Foreground = ThemeHelper.GetLightBlueBrush();
            }
        }

        if (_tocCard != null)
            _tocCard.Background = ThemeHelper.GetCardBackgroundBrush();

        if (_tocTitleTextBlock != null)
            _tocTitleTextBlock.Foreground = ThemeHelper.GetTextBrush();

        if (_tocToggleGlyph != null)
            _tocToggleGlyph.Foreground = GetAccentBrush();

        if (_tocToggleButton != null)
            _tocToggleButton.Background = ThemeHelper.GetCardBackgroundBrush();

        foreach (var item in _tocItems)
        {
            if (ReferenceEquals(item, _activeTocItem))
            {
                item.Text.FontWeight = FontWeight.Bold;
                item.Text.Foreground = GetAccentBrush();
            }
            else
            {
                item.Text.FontWeight = FontWeight.Normal;
                item.Text.Foreground = ThemeHelper.GetSubTextBrush();
            }
        }
    }
}