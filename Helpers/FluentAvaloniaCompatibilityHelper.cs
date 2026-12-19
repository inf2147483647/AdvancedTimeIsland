using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;

namespace AdvancedTimeIsland.Helpers;

public static class FluentAvaloniaCompatibilityHelper
{
    private static bool? _isV3;

    // FluentAvalonia 控件类型在进程内恒定，Type.GetType 每次都做程序集枚举式解析，
    // 而单个汉服页面就会触发约 8 次、各设置页反复触发，这里全局记忆化。
    private static readonly ConcurrentDictionary<string, Type?> FaTypeCache = new();

    private static Type? ResolveFaType(string assemblyQualifiedName)
        => FaTypeCache.GetOrAdd(assemblyQualifiedName, static name => System.Type.GetType(name));

    public static bool IsV3
    {
        get
        {
            if (_isV3.HasValue)
                return _isV3.Value;

            _isV3 = CheckIsV3();
            return _isV3.Value;
        }
    }

    private static bool CheckIsV3()
    {
        try
        {
            var infoBarType = ResolveFaType("FluentAvalonia.UI.Controls.FAInfoBar, FluentAvalonia");
            if (infoBarType != null)
                return true;

            var contentDialogType = ResolveFaType("FluentAvalonia.UI.Controls.FAContentDialog, FluentAvalonia");
            if (contentDialogType != null)
                return true;
        }
        catch
        {
        }

        return false;
    }

    /// <summary>
    /// 安全地跳转到 ClassIsland 设置页面（支持 hideDefault 的隐藏页）。
    /// 原生 URI 导航在目标页为隐藏页时，ClassIsland 的 SelectNavigationItem 会取消当前导航项的选中状态，
    /// 进而触发 FluentAvalonia NavigationView 在 SelectedItem 变为 null 时抛出 NullReferenceException。
    /// 这里在导航前先清空导航栏的选择状态，使后续“取消选中”循环变为空操作，从而规避该崩溃。
    /// </summary>
    /// <param name="owner">用于定位设置窗口的任意控件，通常传入页面自身。</param>
    /// <param name="pageId">目标设置页面的 Id。</param>
    public static void NavigateToSettingsPage(Control? owner, string pageId)
    {
        if (string.IsNullOrEmpty(pageId))
        {
            return;
        }

        ResetSettingsNavigationSelection(owner);

        IAppHost.TryGetService<IUriNavigationService>()?
            .NavigateWrapped(new Uri($"classisland://app/settings/{pageId}?ci_keepHistory=true"));
    }

    /// <summary>
    /// 清空设置窗口导航栏（FluentAvalonia NavigationView）的当前选中项，
    /// 避免隐藏页导航过程中 FluentAvalonia 因 SelectedItem 置空而抛出 NullReferenceException。
    /// </summary>
    private static void ResetSettingsNavigationSelection(Control? owner)
    {
        if (owner == null)
        {
            return;
        }

        try
        {
            if (TopLevel.GetTopLevel(owner) is not Avalonia.Visual root)
            {
                return;
            }

            var navigationView = root.GetVisualDescendants().FirstOrDefault(v =>
                v.GetType().FullName is "FluentAvalonia.UI.Controls.NavigationView"
                    or "FluentAvalonia.UI.Controls.FANavigationView");
            if (navigationView == null)
            {
                return;
            }

            var navigationViewType = navigationView.GetType();

            // FluentAvalonia 会先置位“选中后触发 ItemInvoked”标记，
            // 若该标记为 true 且 SelectedItem 被置空，NavigationView 会走到 RaiseItemInvoked(null, ...) 并崩溃。
            // 该字段在 2.x / 3.x 中名称一致，故通过反射清除。
            navigationViewType
                .GetField("_shouldRaiseItemInvokedAfterSelection",
                    BindingFlags.Instance | BindingFlags.NonPublic)?
                .SetValue(navigationView, false);

            navigationViewType.GetProperty("SelectedItem")?.SetValue(navigationView, null);
        }
        catch
        {
        }
    }

    public static Control CreateInfoBar()
    {
        if (IsV3)
        {
            return CreateV3InfoBar();
        }
        else
        {
            return CreateV2InfoBar();
        }
    }

    private static Control CreateV3InfoBar()
    {
        var type = ResolveFaType("FluentAvalonia.UI.Controls.FAInfoBar, FluentAvalonia");
        if (type != null)
        {
            return (Control)Activator.CreateInstance(type)!;
        }
        return CreateV2InfoBar();
    }

    private static Control CreateV2InfoBar()
    {
        var type = ResolveFaType("FluentAvalonia.UI.Controls.InfoBar, FluentAvalonia");
        if (type != null)
        {
            return (Control)Activator.CreateInstance(type)!;
        }
        return new Border();
    }

    public static void SetInfoBarProperty(Control infoBar, string propertyName, object value)
    {
        if (infoBar == null)
            return;

        var type = infoBar.GetType();
        var property = type.GetProperty(propertyName);
        if (property != null)
        {
            property.SetValue(infoBar, value);
        }
    }

    public static object GetInfoBarProperty(Control infoBar, string propertyName)
    {
        if (infoBar == null)
            return null!;

        var type = infoBar.GetType();
        var property = type.GetProperty(propertyName);
        if (property != null)
        {
            return property.GetValue(infoBar)!;
        }
        return null!;
    }

    public static void AddInfoBarClosedHandler(Control infoBar, EventHandler handler)
    {
        if (infoBar == null)
            return;

        var type = infoBar.GetType();
        var eventInfo = type.GetEvent("Closed");
        if (eventInfo != null)
        {
            var delegateType = eventInfo.EventHandlerType;
            var convertedHandler = ConvertEventHandler(handler, delegateType);
            eventInfo.AddEventHandler(infoBar, convertedHandler);
        }
    }

    public static object CreateContentDialog()
    {
        if (IsV3)
        {
            return CreateV3ContentDialog();
        }
        else
        {
            return CreateV2ContentDialog();
        }
    }

    private static object CreateV3ContentDialog()
    {
        var type = ResolveFaType("FluentAvalonia.UI.Controls.FAContentDialog, FluentAvalonia");
        if (type != null)
        {
            return Activator.CreateInstance(type)!;
        }
        return CreateV2ContentDialog();
    }

    private static object CreateV2ContentDialog()
    {
        var type = ResolveFaType("FluentAvalonia.UI.Controls.ContentDialog, FluentAvalonia");
        if (type != null)
        {
            return Activator.CreateInstance(type)!;
        }
        return new object();
    }

    public static void SetContentDialogProperty(object dialog, string propertyName, object value)
    {
        if (dialog == null)
            return;

        var type = dialog.GetType();
        var property = type.GetProperty(propertyName);
        if (property != null)
        {
            property.SetValue(dialog, value);
        }
    }

    public static object GetContentDialogProperty(object dialog, string propertyName)
    {
        if (dialog == null)
            return null!;

        var type = dialog.GetType();
        var property = type.GetProperty(propertyName);
        if (property != null)
        {
            return property.GetValue(dialog)!;
        }
        return null!;
    }

    public static void AddContentDialogButtonClickHandler(object dialog, string eventName, EventHandler handler)
    {
        if (dialog == null)
            return;

        var type = dialog.GetType();
        var eventInfo = type.GetEvent(eventName);
        if (eventInfo != null)
        {
            var delegateType = eventInfo.EventHandlerType;
            var convertedHandler = ConvertEventHandler(handler, delegateType);
            eventInfo.AddEventHandler(dialog, convertedHandler);
        }
    }

    private static Delegate ConvertEventHandler(EventHandler handler, Type targetDelegateType)
    {
        if (handler == null || targetDelegateType == null)
            return handler;

        if (targetDelegateType == typeof(EventHandler))
            return handler;

        var invokeMethod = targetDelegateType.GetMethod("Invoke");
        if (invokeMethod == null)
            return handler;

        var parameters = invokeMethod.GetParameters();
        if (parameters.Length != 2)
            return handler;

        var senderType = parameters[0].ParameterType;
        var argsType = parameters[1].ParameterType;

        var genericType = typeof(EventHandlerAdapter<,>).MakeGenericType(senderType, argsType);
        var adapter = Activator.CreateInstance(genericType, handler);
        var adapterMethod = genericType.GetMethod("Invoke")!;

        return Delegate.CreateDelegate(targetDelegateType, adapter, adapterMethod);
    }

    private class EventHandlerAdapter<TSender, TArgs>
    {
        private readonly EventHandler _handler;

        public EventHandlerAdapter(EventHandler handler)
        {
            _handler = handler;
        }

        public void Invoke(TSender sender, TArgs args)
        {
            _handler?.Invoke(sender, args as EventArgs ?? EventArgs.Empty);
        }
    }

    public static void AddLostFocusHandler(InputElement element, EventHandler<RoutedEventArgs> handler)
    {
        if (element == null)
            return;

        var type = element.GetType();
        var eventInfo = type.GetEvent("LostFocus");
        if (eventInfo != null)
        {
            var delegateType = eventInfo.EventHandlerType;
            var convertedHandler = ConvertRoutedEventHandler(handler, delegateType);
            eventInfo.AddEventHandler(element, convertedHandler);
        }
    }

    private static Delegate ConvertRoutedEventHandler(EventHandler<RoutedEventArgs> handler, Type targetDelegateType)
    {
        if (handler == null || targetDelegateType == null)
            return handler;

        if (targetDelegateType == typeof(EventHandler<RoutedEventArgs>))
            return handler;

        var invokeMethod = targetDelegateType.GetMethod("Invoke");
        if (invokeMethod == null)
            return handler;

        var parameters = invokeMethod.GetParameters();
        if (parameters.Length != 2)
            return handler;

        var senderType = parameters[0].ParameterType;
        var argsType = parameters[1].ParameterType;

        var genericType = typeof(RoutedEventHandlerAdapter<,>).MakeGenericType(senderType, argsType);
        var adapter = Activator.CreateInstance(genericType, handler);
        var adapterMethod = genericType.GetMethod("Invoke")!;

        return Delegate.CreateDelegate(targetDelegateType, adapter, adapterMethod);
    }

    private class RoutedEventHandlerAdapter<TSender, TArgs>
    {
        private readonly EventHandler<RoutedEventArgs> _handler;

        public RoutedEventHandlerAdapter(EventHandler<RoutedEventArgs> handler)
        {
            _handler = handler;
        }

        public void Invoke(TSender sender, TArgs args)
        {
            _handler?.Invoke(sender, args as RoutedEventArgs ?? new RoutedEventArgs());
        }
    }

    public static void AddCheckedHandler(ToggleButton toggleButton, EventHandler<RoutedEventArgs> handler)
    {
        if (toggleButton == null)
            return;

        var type = toggleButton.GetType();
        var eventInfo = type.GetEvent("Checked");
        if (eventInfo != null)
        {
            var delegateType = eventInfo.EventHandlerType;
            var convertedHandler = ConvertRoutedEventHandler(handler, delegateType);
            eventInfo.AddEventHandler(toggleButton, convertedHandler);
            return;
        }

        var isCheckedChangedEvent = type.GetEvent("IsCheckedChanged");
        if (isCheckedChangedEvent != null)
        {
            EventHandler<RoutedEventArgs> wrapper = (sender, args) =>
            {
                var isCheckedProp = type.GetProperty("IsChecked");
                var isChecked = isCheckedProp?.GetValue(toggleButton) as bool?;
                if (isChecked == true)
                {
                    handler?.Invoke(sender, args);
                }
            };
            var delegateType = isCheckedChangedEvent.EventHandlerType;
            var convertedHandler = ConvertRoutedEventHandler(wrapper, delegateType);
            isCheckedChangedEvent.AddEventHandler(toggleButton, convertedHandler);
        }
    }

    public static void AddUncheckedHandler(ToggleButton toggleButton, EventHandler<RoutedEventArgs> handler)
    {
        if (toggleButton == null)
            return;

        var type = toggleButton.GetType();
        var eventInfo = type.GetEvent("Unchecked");
        if (eventInfo != null)
        {
            var delegateType = eventInfo.EventHandlerType;
            var convertedHandler = ConvertRoutedEventHandler(handler, delegateType);
            eventInfo.AddEventHandler(toggleButton, convertedHandler);
            return;
        }

        var isCheckedChangedEvent = type.GetEvent("IsCheckedChanged");
        if (isCheckedChangedEvent != null)
        {
            EventHandler<RoutedEventArgs> wrapper = (sender, args) =>
            {
                var isCheckedProp = type.GetProperty("IsChecked");
                var isChecked = isCheckedProp?.GetValue(toggleButton) as bool?;
                if (isChecked != true)
                {
                    handler?.Invoke(sender, args);
                }
            };
            var delegateType = isCheckedChangedEvent.EventHandlerType;
            var convertedHandler = ConvertRoutedEventHandler(wrapper, delegateType);
            isCheckedChangedEvent.AddEventHandler(toggleButton, convertedHandler);
        }
    }

    public static async System.Threading.Tasks.Task<object> ShowContentDialogAsync(object dialog, TopLevel topLevel)
    {
        if (dialog == null)
            return null!;

        var type = dialog.GetType();
        var method = type.GetMethod("ShowAsync", new[] { typeof(TopLevel) });
        if (method != null)
        {
            var task = method.Invoke(dialog, new object[] { topLevel }) as System.Threading.Tasks.Task;
            if (task != null)
            {
                await task;
                var resultProperty = task.GetType().GetProperty("Result");
                if (resultProperty != null)
                {
                    return resultProperty.GetValue(task)!;
                }
            }
            return null!;
        }

        method = type.GetMethod("ShowAsync", Type.EmptyTypes);
        if (method != null)
        {
            var task = method.Invoke(dialog, null) as System.Threading.Tasks.Task;
            if (task != null)
            {
                await task;
                var resultProperty = task.GetType().GetProperty("Result");
                if (resultProperty != null)
                {
                    return resultProperty.GetValue(task)!;
                }
            }
            return null!;
        }

        return null!;
    }

    public static bool IsContentDialogResultPrimary(object result)
    {
        if (result == null)
            return false;

        var type = result.GetType();
        var name = type.Name;

        if (name == "FAContentDialogResult" || name == "ContentDialogResult")
        {
            var valueField = type.GetField("Primary", BindingFlags.Public | BindingFlags.Static);
            if (valueField != null)
            {
                var primaryValue = valueField.GetValue(null);
                return result.Equals(primaryValue);
            }
        }

        return false;
    }

    public static bool IsContentDialogResultSecondary(object result)
    {
        if (result == null)
            return false;

        var type = result.GetType();
        var name = type.Name;

        if (name == "FAContentDialogResult" || name == "ContentDialogResult")
        {
            var valueField = type.GetField("Secondary", BindingFlags.Public | BindingFlags.Static);
            if (valueField != null)
            {
                var secondaryValue = valueField.GetValue(null);
                return result.Equals(secondaryValue);
            }
        }

        return false;
    }

    public static object GetContentDialogResultPrimary()
    {
        if (IsV3)
        {
            var type = ResolveFaType("FluentAvalonia.UI.Controls.FAContentDialogResult, FluentAvalonia");
            if (type != null)
            {
                var field = type.GetField("Primary", BindingFlags.Public | BindingFlags.Static);
                if (field != null)
                    return field.GetValue(null)!;
            }
        }
        else
        {
            var type = ResolveFaType("FluentAvalonia.UI.Controls.ContentDialogResult, FluentAvalonia");
            if (type != null)
            {
                var field = type.GetField("Primary", BindingFlags.Public | BindingFlags.Static);
                if (field != null)
                    return field.GetValue(null)!;
            }
        }

        return null!;
    }

    public static object GetContentDialogButtonPrimary()
    {
        if (IsV3)
        {
            var type = ResolveFaType("FluentAvalonia.UI.Controls.FAContentDialogButton, FluentAvalonia");
            if (type != null)
            {
                var field = type.GetField("Primary", BindingFlags.Public | BindingFlags.Static);
                if (field != null)
                    return field.GetValue(null)!;
            }
        }
        else
        {
            var type = ResolveFaType("FluentAvalonia.UI.Controls.ContentDialogButton, FluentAvalonia");
            if (type != null)
            {
                var field = type.GetField("Primary", BindingFlags.Public | BindingFlags.Static);
                if (field != null)
                    return field.GetValue(null)!;
            }
        }

        return null!;
    }

    public static object GetInfoBarSeverityWarning()
    {
        if (IsV3)
        {
            var type = ResolveFaType("FluentAvalonia.UI.Controls.FAInfoBarSeverity, FluentAvalonia");
            if (type != null)
            {
                var field = type.GetField("Warning", BindingFlags.Public | BindingFlags.Static);
                if (field != null)
                    return field.GetValue(null)!;
            }
        }
        else
        {
            var type = ResolveFaType("FluentAvalonia.UI.Controls.InfoBarSeverity, FluentAvalonia");
            if (type != null)
            {
                var field = type.GetField("Warning", BindingFlags.Public | BindingFlags.Static);
                if (field != null)
                    return field.GetValue(null)!;
            }
        }

        return 1;
    }

    public static object GetInfoBarSeverityInformational()
    {
        if (IsV3)
        {
            var type = ResolveFaType("FluentAvalonia.UI.Controls.FAInfoBarSeverity, FluentAvalonia");
            if (type != null)
            {
                var field = type.GetField("Informational", BindingFlags.Public | BindingFlags.Static);
                if (field != null)
                    return field.GetValue(null)!;
            }
        }
        else
        {
            var type = ResolveFaType("FluentAvalonia.UI.Controls.InfoBarSeverity, FluentAvalonia");
            if (type != null)
            {
                var field = type.GetField("Informational", BindingFlags.Public | BindingFlags.Static);
                if (field != null)
                    return field.GetValue(null)!;
            }
        }

        return 0;
    }

    public static object GetInfoBarSeverityError()
    {
        if (IsV3)
        {
            var type = ResolveFaType("FluentAvalonia.UI.Controls.FAInfoBarSeverity, FluentAvalonia");
            if (type != null)
            {
                var field = type.GetField("Error", BindingFlags.Public | BindingFlags.Static);
                if (field != null)
                    return field.GetValue(null)!;
            }
        }
        else
        {
            var type = ResolveFaType("FluentAvalonia.UI.Controls.InfoBarSeverity, FluentAvalonia");
            if (type != null)
            {
                var field = type.GetField("Error", BindingFlags.Public | BindingFlags.Static);
                if (field != null)
                    return field.GetValue(null)!;
            }
        }

        return 2;
    }

    public static object GetInfoBarSeveritySuccess()
    {
        if (IsV3)
        {
            var type = ResolveFaType("FluentAvalonia.UI.Controls.FAInfoBarSeverity, FluentAvalonia");
            if (type != null)
            {
                var field = type.GetField("Success", BindingFlags.Public | BindingFlags.Static);
                if (field != null)
                    return field.GetValue(null)!;
            }
        }
        else
        {
            var type = ResolveFaType("FluentAvalonia.UI.Controls.InfoBarSeverity, FluentAvalonia");
            if (type != null)
            {
                var field = type.GetField("Success", BindingFlags.Public | BindingFlags.Static);
                if (field != null)
                    return field.GetValue(null)!;
            }
        }

        return 3;
    }

    public static Control CreateSettingsExpander()
    {
        if (IsV3)
        {
            var type = ResolveFaType("FluentAvalonia.UI.Controls.FASettingsExpander, FluentAvalonia");
            if (type != null)
            {
                return (Control)Activator.CreateInstance(type)!;
            }
        }
        else
        {
            var type = ResolveFaType("FluentAvalonia.UI.Controls.SettingsExpander, FluentAvalonia");
            if (type != null)
            {
                return (Control)Activator.CreateInstance(type)!;
            }
        }

        return new Border();
    }

    public static Control CreateSettingsExpanderItem()
    {
        if (IsV3)
        {
            var type = ResolveFaType("FluentAvalonia.UI.Controls.FASettingsExpanderItem, FluentAvalonia");
            if (type != null)
            {
                return (Control)Activator.CreateInstance(type)!;
            }
        }
        else
        {
            var type = ResolveFaType("FluentAvalonia.UI.Controls.SettingsExpanderItem, FluentAvalonia");
            if (type != null)
            {
                return (Control)Activator.CreateInstance(type)!;
            }
        }

        return new Border();
    }

    public static void SetSettingsExpanderProperty(Control expander, string propertyName, object value)
    {
        if (expander == null)
            return;

        var type = expander.GetType();
        var property = type.GetProperty(propertyName);
        if (property != null)
        {
            property.SetValue(expander, value);
        }
    }

    public static void SetSettingsExpanderItemProperty(Control item, string propertyName, object value)
    {
        if (item == null)
            return;

        var type = item.GetType();
        var property = type.GetProperty(propertyName);
        if (property != null)
        {
            property.SetValue(item, value);
        }
    }

    public static void AddSettingsExpanderClickHandler(Control expander, EventHandler handler)
    {
        if (expander == null)
            return;

        var type = expander.GetType();
        var eventInfo = type.GetEvent("Click");
        if (eventInfo != null)
        {
            var delegateType = eventInfo.EventHandlerType;
            var convertedHandler = ConvertEventHandler(handler, delegateType);
            eventInfo.AddEventHandler(expander, convertedHandler);
        }
    }

    public static object CreateSymbolIconSource(string symbolName)
    {
        // 尝试创建 SymbolIconSource (FA 2.x)
        var iconSourceType = ResolveFaType("FluentAvalonia.UI.Controls.SymbolIconSource, FluentAvalonia");
        if (iconSourceType != null)
        {
            var instance = Activator.CreateInstance(iconSourceType);
            var symbolProperty = iconSourceType.GetProperty("Symbol");
            if (symbolProperty != null && instance != null)
            {
                var symbolType = symbolProperty.PropertyType;
                if (symbolType.IsEnum)
                {
                    // 尝试解析枚举值
                    try
                    {
                        var symbolValue = Enum.Parse(symbolType, symbolName, true);
                        symbolProperty.SetValue(instance, symbolValue);
                    }
                    catch
                    {
                        // 如果解析失败，尝试使用索引值
                        var names = Enum.GetNames(symbolType);
                        if (names.Length > 0)
                        {
                            var defaultValue = Enum.Parse(symbolType, names[0]);
                            symbolProperty.SetValue(instance, defaultValue);
                        }
                    }
                }
            }
            return instance ?? new object();
        }

        // 尝试创建 FASymbolIconSource (FA 3.0)
        iconSourceType = ResolveFaType("FluentAvalonia.UI.Controls.FASymbolIconSource, FluentAvalonia");
        if (iconSourceType != null)
        {
            var instance = Activator.CreateInstance(iconSourceType);
            var symbolProperty = iconSourceType.GetProperty("Symbol");
            if (symbolProperty != null && instance != null)
            {
                var symbolType = symbolProperty.PropertyType;
                if (symbolType.IsEnum)
                {
                    // 尝试解析枚举值
                    try
                    {
                        var symbolValue = Enum.Parse(symbolType, symbolName, true);
                        symbolProperty.SetValue(instance, symbolValue);
                    }
                    catch
                    {
                        // 如果解析失败，尝试使用索引值
                        var names = Enum.GetNames(symbolType);
                        if (names.Length > 0)
                        {
                            var defaultValue = Enum.Parse(symbolType, names[0]);
                            symbolProperty.SetValue(instance, defaultValue);
                        }
                    }
                }
            }
            return instance ?? new object();
        }

        return new object();
    }

    /// <summary>
    /// 使用宿主同款 FluentAvalonia NavigationView 构建左侧设置导航栏，保证导航项的高度、内边距、
    /// 图标列宽、选中指示条、选中/悬停底色、圆角与字体完全沿用宿主官方设置窗口样式。
    /// FA2 类型为 NavigationView / NavigationViewItem，FA3 类型为 FANavigationView / FANavigationViewItem。
    /// 任一环节不可用时返回 null，由调用方回退到自绘导航。
    /// </summary>
    public static Control? CreateNavigationView(
        IReadOnlyList<(string Text, string Glyph)> entries,
        int selectedIndex,
        Action<int>? onSelected,
        double openPaneLength)
    {
        try
        {
            var navType = ResolveFaType("FluentAvalonia.UI.Controls.FANavigationView, FluentAvalonia")
                          ?? ResolveFaType("FluentAvalonia.UI.Controls.NavigationView, FluentAvalonia");
            var itemType = ResolveFaType("FluentAvalonia.UI.Controls.FANavigationViewItem, FluentAvalonia")
                           ?? ResolveFaType("FluentAvalonia.UI.Controls.NavigationViewItem, FluentAvalonia");
            if (navType == null || itemType == null)
            {
                return null;
            }

            var nav = Activator.CreateInstance(navType) as Control;
            if (nav == null)
            {
                return null;
            }

            var navControl = nav;
            navControl.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
            navControl.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch;

            SetFaProperty(navType, navControl, "PaneDisplayMode", "Left");
            SetFaProperty(navType, navControl, "OpenPaneLength", openPaneLength);
            SetFaProperty(navType, navControl, "CompactPaneLength", 48.0);
            SetFaProperty(navType, navControl, "IsPaneOpen", true);
            // 保留原生左上角汉堡按钮（与宿主设置窗口一致），点击即可在 283 展开态与 48 紧凑图标栏之间切换。
            SetFaProperty(navType, navControl, "IsPaneToggleButtonVisible", true);
            SetFaProperty(navType, navControl, "IsBackButtonVisible", false);
            SetFaProperty(navType, navControl, "IsSettingsVisible", false);
            SetFaProperty(navType, navControl, "AlwaysShowHeader", false);
            SetFaProperty(navType, navControl, "SelectionFollowsFocus", false);

            var menuProp = navType.GetProperty("MenuItems");
            var menuItems = menuProp?.GetValue(navControl) as IList<object>;
            if (menuItems == null && menuProp != null)
            {
                menuItems = new System.Collections.Generic.List<object>();
                menuProp.SetValue(navControl, menuItems);
            }

            var createdItems = new System.Collections.Generic.List<object>();
            if (menuItems != null)
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    var item = Activator.CreateInstance(itemType);
                    if (item == null) continue;
                    SetFaProperty(itemType, item, "Content", entries[i].Text);
                    // 宿主设置页导航的 IconSource 用的是 Fluent System Icons 字体（AppBase.FluentIconsFontFamily），
                    // 传入的字形必须是该字体的 Fluent System Icons 码位，不能混用 Segoe Fluent Icons / MDL2 的码位。
                    var icon = CreateFluentGlyphIconSource(entries[i].Glyph);
                    SetFaProperty(itemType, item, "IconSource", icon);
                    SetFaProperty(itemType, item, "SelectsOnInvoked", true);
                    menuItems.Add(item);
                    createdItems.Add(item);
                }
            }

            // 与宿主设置窗口一致，监听 ItemInvoked（鼠标点击与键盘确认都会触发），而不是依赖 PointerPressed 时机。
            int currentIndex = selectedIndex;
            bool invokedAttached = false;
            if (onSelected != null && createdItems.Count > 0)
            {
                try
                {
                    var invokedEvent = navType.GetEvent("ItemInvoked");
                    var handlerType = invokedEvent?.EventHandlerType;
                    var invokeMethod = handlerType?.GetMethod("Invoke");
                    var parameters = invokeMethod?.GetParameters();
                    if (invokedEvent != null && handlerType != null && parameters is { Length: 2 })
                    {
                        var adapterType = typeof(ReflectedEventAdapter<,>).MakeGenericType(
                            parameters[0].ParameterType, parameters[1].ParameterType);
                        var adapter = Activator.CreateInstance(adapterType)!;
                        Action<object?, object?> callback = (_, args) =>
                        {
                            if (args == null) return;
                            var argsType = args.GetType();
                            var container = argsType.GetProperty("InvokedItemContainer")?.GetValue(args)
                                            ?? argsType.GetProperty("InvokedItem")?.GetValue(args);
                            int index = createdItems.FindIndex(x =>
                                ReferenceEquals(x, container) || Equals(x, container));
                            if (index < 0 || index == currentIndex) return;
                            currentIndex = index;
                            onSelected(index);
                        };
                        adapterType.GetField("Handler")!.SetValue(adapter, callback);
                        var adapterInvoke = adapterType.GetMethod("Invoke")!;
                        var del = Delegate.CreateDelegate(handlerType, adapter, adapterInvoke);
                        invokedEvent.AddEventHandler(navControl, del);
                        invokedAttached = true;
                    }
                }
                catch
                {
                    invokedAttached = false;
                }
            }

            if (!invokedAttached && onSelected != null)
            {
                for (int i = 0; i < createdItems.Count; i++)
                {
                    if (createdItems[i] is not InputElement input) continue;
                    int index = i;
                    input.AddHandler(InputElement.PointerPressedEvent,
                        (_, _) =>
                        {
                            if (index == currentIndex) return;
                            currentIndex = index;
                            onSelected(index);
                        }, RoutingStrategies.Bubble, handledEventsToo: true);
                }
            }

            if (createdItems.Count > 0 && selectedIndex >= 0 && selectedIndex < createdItems.Count)
            {
                var selectedItem = createdItems[selectedIndex];
                // 等模板与选择模型就绪后再设置 SelectedItem（与宿主设置窗口在页面加载后选中的时机一致），
                // 避免模板应用前设置不生效导致初始项没有选中样式。
                navControl.Loaded += (_, _) =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        try
                        {
                            navType.GetProperty("SelectedItem")?.SetValue(navControl, selectedItem);
                        }
                        catch
                        {
                        }
                    }, DispatcherPriority.Background);
                };
            }

            return navControl;
        }
        catch
        {
            return null;
        }
    }

    private sealed class ReflectedEventAdapter<TSender, TArgs>
    {
        public Action<object?, object?>? Handler;
        public void Invoke(TSender? sender, TArgs args) => Handler?.Invoke(sender, args);
    }

    private static void SetFaProperty(Type type, object target, string propertyName, object? value)
    {
        try
        {
            var property = type.GetProperty(propertyName);
            if (property == null || !property.CanWrite)
            {
                return;
            }

            if (value is string s && property.PropertyType.IsEnum)
            {
                var enumValue = Enum.Parse(property.PropertyType, s, ignoreCase: true);
                property.SetValue(target, enumValue);
                return;
            }

            if (property.PropertyType == typeof(double) && value is int intValue)
            {
                property.SetValue(target, (double)intValue);
                return;
            }

            if (property.PropertyType == typeof(double) && value is float floatValue)
            {
                property.SetValue(target, (double)floatValue);
                return;
            }

            if (value != null && !property.PropertyType.IsInstanceOfType(value))
            {
                return;
            }

            property.SetValue(target, value);
        }
        catch
        {
        }
    }

    /// <summary>
    /// 按 ClassIsland 官方的 Fluent Icons 字形创建图标源（如关于页「回声洞」的 <c>\uE55F</c>）。
    /// FA2 的 <c>FontIconSource</c> 与 FA3 的 <c>FAFontIconSource</c> 类型名不同，这里按运行时版本反射创建，
    /// 字体统一取宿主的 <see cref="ClassIsland.Core.AppBase.FluentIconsFontFamily"/>，保证与官方图标字形一致。
    /// </summary>
    public static object CreateFluentGlyphIconSource(string glyph)
    {
        var iconSourceType = ResolveFaType("FluentAvalonia.UI.Controls.FAFontIconSource, FluentAvalonia")
                             ?? ResolveFaType("FluentAvalonia.UI.Controls.FontIconSource, FluentAvalonia");
        if (iconSourceType == null)
        {
            return CreateSymbolIconSource("Comment");
        }

        var instance = Activator.CreateInstance(iconSourceType)!;
        iconSourceType.GetProperty("FontFamily")?.SetValue(instance, ClassIsland.Core.AppBase.FluentIconsFontFamily);
        iconSourceType.GetProperty("Glyph")?.SetValue(instance, glyph);
        return instance;
    }

    public static void NavigateBack(Control control)
    {
        if (control == null)
            return;

        var container = Avalonia.Controls.TopLevel.GetTopLevel(control);

        // Avalonia 12 的 NavigationPage 宿主（ClassIsland 2.1 设置窗口）：直接操作导航栈返回。
        // 目标页在导航离开时被 Unmount（其 SettingsContentPage 的 Decorator.Child 被置空），
        // 因此必须先反射调用其 Mount() 重新挂载，再 PopAsync，否则返回后只剩空壳。
        if (container != null)
        {
            foreach (var ancestor in control.GetVisualAncestors())
            {
                if (ancestor.GetType().GetProperty("NavigationStack", BindingFlags.Public | BindingFlags.Instance)?
                        .GetValue(ancestor) is not System.Collections.IEnumerable stack)
                {
                    continue;
                }

                var pages = stack.Cast<object>().ToList();
                if (pages.Count < 2)
                {
                    continue;
                }

                var destination = pages[^2];
                destination.GetType().GetMethod("Mount", BindingFlags.Public | BindingFlags.Instance,
                        null, Type.EmptyTypes, null)?
                    .Invoke(destination, null);

                var popAsync = ancestor.GetType().GetMethod("PopAsync", BindingFlags.Public | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);
                if (popAsync != null)
                {
                    popAsync.Invoke(ancestor, null);
                    return;
                }
            }
        }

        // 其他宿主（如 ViewHost）：走 ViewBase.TryGoBack，它会自行处理挂载与返回
        if (container?.GetType().GetMethod("TryGoBack", BindingFlags.Public | BindingFlags.Instance,
                null, Type.EmptyTypes, null) is { } tryGoBack
            && tryGoBack.Invoke(container, null) is not false)
        {
            return;
        }

        // FA 2.x 与 FA 3.0 的 Frame / NavigationView 回退路径
        var frameTypes = new[]
        {
            ResolveFaType("FluentAvalonia.UI.Controls.Frame, FluentAvalonia"),
            ResolveFaType("FluentAvalonia.UI.Controls.FAFrame, FluentAvalonia")
        };

        var navigationViewTypes = new[]
        {
            ResolveFaType("FluentAvalonia.UI.Controls.NavigationView, FluentAvalonia"),
            ResolveFaType("FluentAvalonia.UI.Controls.FANavigationView, FluentAvalonia")
        };

        foreach (var ancestor in control.GetVisualAncestors())
        {
            var ancestorType = ancestor.GetType();

            foreach (var frameType in frameTypes)
            {
                if (frameType != null && frameType.IsAssignableFrom(ancestorType))
                {
                    var goBackMethod = ancestorType.GetMethod("GoBack", Type.EmptyTypes);
                    if (goBackMethod != null)
                    {
                        goBackMethod.Invoke(ancestor, null);
                        return;
                    }
                }
            }

            foreach (var navViewType in navigationViewTypes)
            {
                if (navViewType != null && navViewType.IsAssignableFrom(ancestorType))
                {
                    var goBackMethod = ancestorType.GetMethod("GoBack", Type.EmptyTypes);
                    if (goBackMethod != null)
                    {
                        goBackMethod.Invoke(ancestor, null);
                        return;
                    }
                }
            }
        }

        if (container == null)
        {
            return;
        }

        foreach (var frameType in frameTypes)
        {
            var frame = FindVisualChildOfType(container, frameType);
            if (frame != null)
            {
                var goBackMethod = frame.GetType().GetMethod("GoBack", Type.EmptyTypes);
                goBackMethod?.Invoke(frame, null);
                return;
            }
        }

        foreach (var navViewType in navigationViewTypes)
        {
            var navView = FindVisualChildOfType(container, navViewType);
            if (navView != null)
            {
                var goBackMethod = navView.GetType().GetMethod("GoBack", Type.EmptyTypes);
                goBackMethod?.Invoke(navView, null);
                return;
            }
        }
    }

    private static object? FindVisualChildOfType(Avalonia.Visual visual, Type targetType)
    {
        if (visual == null || targetType == null)
            return null;

        if (targetType.IsAssignableFrom(visual.GetType()))
        {
            return visual;
        }

        foreach (var child in visual.GetVisualChildren())
        {
            var result = FindVisualChildOfType(child, targetType);
            if (result != null)
            {
                return result;
            }
        }

        return null;
    }

    // ==================== 对话框宿主窗口解析（FA2/FA3 兼容） ====================

    /// <summary>
    /// 解析可用于 ShowDialog 的宿主窗口。
    /// 【FA3 兼容】FluentAvalonia 3 / Avalonia 12 下 VisualRoot 可能是 TopLevelHost 而**不是** Window，
    /// 直接强转 (Window)VisualRoot 会抛 InvalidCastException；若发生在 async void 事件处理器中，
    /// 异常会冒泡到 TaskScheduler，宿主据此判定"插件引发异常"并自动禁用整个插件。
    /// 逐级兜底：可视化祖先链 → TopLevel（仅当确实是 Window）→ 应用主窗口；全部失败返回 null。
    /// </summary>
    public static Window? ResolveOwnerWindow(Visual? anchor)
    {
        try
        {
            Visual? v = anchor;
            while (v != null)
            {
                if (v is Window w) return w;
                v = v.GetVisualParent();
            }
        }
        catch { }

        try
        {
            if (anchor != null && TopLevel.GetTopLevel(anchor) is Window w2) return w2;
        }
        catch { }

        try
        {
            if (Application.Current?.ApplicationLifetime is
                Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                return desktop.MainWindow;
        }
        catch { }

        return null;
    }

    /// <summary>
    /// 安全显示对话框：解析不到宿主窗口时降级为非模态显示；任何异常都不冒泡
    /// （避免因宿主/主题差异导致对话框问题进而使插件被整体禁用）。
    /// </summary>
    public static async Task ShowDialogSafeAsync(Window dialog, Visual? anchor)
    {
        try
        {
            var owner = ResolveOwnerWindow(anchor);
            if (owner != null)
            {
                await dialog.ShowDialog(owner);
                return;
            }
            dialog.Show();
        }
        catch
        {
        }
    }
}