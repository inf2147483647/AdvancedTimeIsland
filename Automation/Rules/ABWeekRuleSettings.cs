namespace AdvancedTimeIsland.Automation.Rules;

/// <summary>
/// AB 周规则设置
/// 学期开始日自动取自宿主（ClassIsland 单周开始时间），
/// A 单周固定为奇数组（第 1、3、5… 周），B 双周为偶数组（第 2、4、6… 周）。
/// </summary>
public class ABWeekRuleSettings
{
    /// <summary>判断条件：当前是否为 A 单周（false 表示判断当前是否为 B 双周）。</summary>
    public bool ExpectAWeek { get; set; } = true;
}