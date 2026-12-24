using System;
using System.Collections.Generic;
using System.Diagnostics;
using AdvancedTimeIsland.Helpers;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Enums.SettingsWindow;

namespace AdvancedTimeIsland.Views.Settings;

/// <summary>
/// 反馈问题页面：提供 GitHub Issue 与 GitCode 两条提交渠道。
/// 由各版本插件设置中"插件设置 → 通用设置"的"反馈问题"项导航进入
/// （hideDefault=true：不显示在设置导航列表中，仅通过 classisland:// URI 进入）。
/// 样式与交互继承 <see cref="HanfuPageTemplate"/>，随主题深浅自适应。
/// </summary>
[SettingsPageInfo("AdvancedTimeIslandIssueFeedback", "反馈问题", true, SettingsPageCategory.Debug)]
public class IssueFeedbackPage : HanfuPageTemplate
{
    private const string GitHubIssueUrl =
        "https://github.com/inf2147483647/AdvancedTimeIsland/issues/new/choose";

    private const string GitCodeIssueUrl =
        "https://gitcode.com/inf2147483647/AdvancedTimeIsland/issues/create?type=template&title=Bug+%E5%8F%8D%E9%A6%88&template=.github%252FISSUE_TEMPLATE%252FBugReport.yml";

    /// <summary>已创建的按钮，供主题切换时统一刷新配色。</summary>
    private readonly List<Button> _feedbackButtons = new();

    /// <summary>各提交按钮内的 Issue 数量徽章图片（由 <see cref="IssueBadgeHelper"/> 在后台预取/周期刷新）。</summary>
    private readonly Dictionary<IssueBadgePlatform, Image> _badgeImages = new();

    protected override void BuildContent(StackPanel panel)
    {
        // 顶部说明（会被模板统一记录，主题切换时自动重设配色）
        AddParagraph(panel, "在使用过程中遇到问题或有改进建议？请通过以下任一渠道提交 issue，帮助我们做得更好：");

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0)
        };

        AddFeedbackButton(buttonPanel, "GitHub提交issue", GitHubIssueUrl, IssueBadgePlatform.GitHub);
        AddFeedbackButton(buttonPanel, "GitCode提交issue", GitCodeIssueUrl, IssueBadgePlatform.GitCode);

        panel.Children.Add(buttonPanel);
    }

    private void AddFeedbackButton(StackPanel panel, string text, string url, IssueBadgePlatform? badgePlatform = null)
    {
        var textBlock = new TextBlock
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center
        };

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        content.Children.Add(textBlock);

        if (badgePlatform is { } platform)
        {
            // 徽章由 IssueBadgeHelper 在插件初始化时预取并每 5 分钟刷新，
            // 尚未加载成功前隐藏，避免文字旁出现空白占位。
            var badgeImage = new Image
            {
                Height = 20,
                Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false
            };
            content.Children.Add(badgeImage);
            _badgeImages[platform] = badgeImage;
            ApplyBadge(platform, IssueBadgeHelper.GetCurrent(platform));
        }

        var button = new Button
        {
            Content = content,
            FontSize = 16,
            Padding = new Thickness(16, 12),
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };

        UpdateButtonStyle(button);
        _feedbackButtons.Add(button);

        button.Click += (_, _) => OpenUrl(url);

        panel.Children.Add(button);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        IssueBadgeHelper.Updated += OnIssueBadgeUpdated;
        foreach (var platform in _badgeImages.Keys)
        {
            ApplyBadge(platform, IssueBadgeHelper.GetCurrent(platform));
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        IssueBadgeHelper.Updated -= OnIssueBadgeUpdated;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnIssueBadgeUpdated(IssueBadgePlatform platform, Bitmap bitmap)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyBadge(platform, bitmap);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ApplyBadge(platform, bitmap));
        }
    }

    private void ApplyBadge(IssueBadgePlatform platform, Bitmap? bitmap)
    {
        if (bitmap == null || !_badgeImages.TryGetValue(platform, out var badgeImage))
        {
            return;
        }

        badgeImage.Source = bitmap;
        badgeImage.IsVisible = true;
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch
        {
            // 忽略打开链接错误
        }
    }

    private void UpdateButtonStyle(Button button)
    {
        var isDark = ThemeHelper.IsDarkTheme();
        button.Background = isDark
            ? new SolidColorBrush(Color.Parse("#37373D"))
            : new SolidColorBrush(Color.Parse("#E8E8E8"));
        // 已开发（可用）状态：文字用主题强调色
        button.Foreground = GetAccentBrush();
        // 按钮内容改为 StackPanel 后 TextBlock 不继承 Button.Foreground，需同步强调色
        if (button.Content is StackPanel contentPanel)
        {
            foreach (var child in contentPanel.Children)
            {
                if (child is TextBlock contentText)
                {
                    contentText.Foreground = button.Foreground;
                }
            }
        }
        button.BorderBrush = isDark
            ? new SolidColorBrush(Color.Parse("#444444"))
            : new SolidColorBrush(Color.Parse("#CCCCCC"));
        button.BorderThickness = new Thickness(1);
    }

    protected override void UpdateThemeColors()
    {
        base.UpdateThemeColors();
        foreach (var button in _feedbackButtons)
        {
            UpdateButtonStyle(button);
        }
    }
}
