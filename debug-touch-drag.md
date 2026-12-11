# Debug Session: touch-drag（悬浮窗触摸拖不动）

## 症状
- 触摸屏手指按住悬浮时间表拖动：窗口不动（"拖不动"）。鼠标拖动正常。
- 历史：2.0.7.1（commit 685908f）触摸拖动可用；之后 10 次修复（至 7a3eb60）全部失败。
- 已尝试并被真机日志否定/推翻的方向（见 大肥鱼的小本本.md L377-435）：
  1. 临时去掉 WS_EX_NOACTIVATE（_touchActivationBoost）——被推翻；
  2. Avalonia 侧接续"鼠标左键按下"事件 + GetAsyncKeyState 看门狗——失败；
  3. WM_POINTER* 子类化 + GetPointerInfo 轮询——真机"指针流中途断流"，误判抬手；
  4. WM_LBUTTON* 子类化——真机日志显示触摸期间几乎没有 WM_LBUTTONDOWN；
  5. GetCursorPos + GetAsyncKeyState 轮询——触摸不驱动光标，完全不可用；
  6. 回滚到纯 Avalonia 指针事件路径（7a3eb60，与 2.0.7.1 行为一致）——仍然拖不动。
- 静态检查结论：Avalonia 11/12 Win32 后端均处理 WM_POINTERDOWN/UPDATE/UP（_wmPointerEnabled=Win8+），
  代码路径存在；2.0.7.1 与当前的 PointerPressed/Moved/Released 逻辑几乎一致。
  → 回归点不在拖拽处理代码本身，而在"触摸消息→Avalonia 事件"链路或拖动启动后的某个抑制条件。
  没有真机运行时证据无法再进一步，盲改已 10 次失败。

## 环境
- 复现设备：触摸屏真机（seewo 等），Windows；开发机无触摸硬件。
- 构建：net8（ClassIsland 2.0.x / Avalonia 11.3.x / FA2）+ net10（ClassIsland 2.1.x / Avalonia 12.x / FA3）双 Target。
- 两套悬浮窗实现都要插桩：进程内 Services/FloatingScheduleService.cs 与独立进程 FloatScheduleChildWindow.cs。

## 证据通道
- 本机无法复现触摸 → 插桩日志写入**测试机桌面**：`%USERPROFILE%\Desktop\ATI-touch-drag.ndjson`（项目规则 13）。
- 由用户安装 cipx → 手指拖动若干次 → 回传该文件。

## 假设（可证伪）
- H1 触摸消息根本没到达悬浮窗 HWND（WndProc 探针无 WM_POINTERDOWN）
  → 指向窗口样式/层级/嵌入/点击穿透状态异常（与设置不符）。
- H2 WM_POINTERDOWN/UPDATE 到达窗口，但 Avalonia 未产生 PointerPressed/Moved（窗口级 tunnel 钩子无事件）
  → 指向 Avalonia 命中测试失败 / 内部控件吞事件 / GetDevicePointerInfo 异常。
- H3 Avalonia 事件正常、BeginDrag 已执行，但位置写入被条件拦截（_dragActiveAv 未置位、clamp、_hideAnimActiveAv、点击穿透早退等）
  → 日志里 BeginDrag/ApplyDragFrame 有记录而窗口不动。
- H4 拖动中途指针流被系统取消（WM_POINTERCAPTURECHANGED / WM_POINTERLEAVE / TouchCancel），且与某个周期动作（50ms 层级刷新 SetWindowPos、样式重写、SizeToContent 切换、嵌入层）同刻发生
  → 对比时间戳找共因。
- H5 回归与宿主/Avalonia 版本相关：net10（Avalonia 12）坏而 net8（Avalonia 11.3）好（或相反）
  → 两份日志按 pid/构建对比。

## 插桩点（首个代码改动 = 仅插桩，不动业务逻辑）
1. `TouchDragProbe`（临时文件，诊断后删除）：NDJSON 写桌面；每条含 pid/tick/src/evt/detail；按事件名限流。
2. WndProc 子类化探针（两窗 Opened 后安装，Closed 卸载）：
   WM_POINTERDOWN/UPDATE/UP、WM_POINTERLEAVE/CAPTURECHANGED/ACTIVATE、WM_NCPOINTER*、
   WM_LBUTTONDOWN/UP、WM_MOUSEMOVE（限流）、WM_WINDOWPOSCHANGED、WM_STYLECHANGED、
   WM_CAPTURECHANGED、WM_CANCELMODE、WM_ACTIVATE、WM_NCHITTEST（重限流）。
3. Avalonia 窗口级 tunnel+bubble 钩子：PointerPressed/Moved/Released/CaptureLost 的
   Pointer.Type/Id、位置、e.Source 类型、e.Handled。
4. 拖动生命周期：Pressed 入口（含早退原因）、BeginDrag（锚点+exStyle+父窗口类名+layer+clickthrough+Topmost）、
   首个 MoveDrag、ApplyDragFrame 落位（限流）、EndDrag（原因）。

## 进度
- [x] 静态分诊、假设列表
- [x] 插桩构建交付（Build-Package.ps1 双变体 SUCCESS，2026-12-11）
  - 插桩文件：Shared/FloatingSchedule/TouchDragProbe.cs（新增，临时）
  - 挂钩：Services/FloatingScheduleService.cs（svc）、AdvancedTimeIslandFloatSchedule/FloatScheduleChildWindow.cs（child）
  - 仅记录不改行为；诊断结束后整体移除
- [ ] 真机证据回收与分析（等待用户回传 桌面\ATI-touch-drag.ndjson）
- [ ] 最小修复 + 修复后日志对比
- [ ] 清理插桩 / 更新 CHANGELOG、小本本 / Build-Package

## 产物路径
- DEBUG_EVIDENCE_DIR: 测试机桌面（`%USERPROFILE%\Desktop\ATI-touch-drag.ndjson`）
- 日志文件: ATI-touch-drag.ndjson（开发机无触摸，不在此机产生）
