# NewDesktop 高优先级开机启动

不是"启动文件夹放快捷方式"，而是**计划任务 + 启动器 + 进程优先级类**：

1. 登录时由计划任务拉起 `NewDesktop.Bootstrapper.exe`，无延迟，不受 UAC 弹窗影响；
2. 启动器轮询 `SHELLDLL_DefView`，等 explorer 桌面层真正就绪再启动 `NewDesktop.exe`，
   避免起太早导致 `DesktopAttacher` 找不到桌面、窗口变成普通窗口；
3. 用 `CREATE_SUSPENDED` 创建 `NewDesktop.exe`，先 `SetPriorityClass(HIGH_PRIORITY_CLASS)`
   再 `ResumeThread`，主程序从第一条指令起就是高优先级；
4. 默认拉起后启动器就退出，不在后台常驻——开发时杀进程重新构建，不会被反复拉起。
   加 `-Watch` 才开启守护：异常退出指数退避重启，连续 3 次秒崩就放弃，不和开发者抢文件锁。
   explorer 重启后的桌面层恢复由主程序自己的 `DesktopSurface` 看护，启动器不插手；
5. 卸载时用 `--stop` 通知守护退出，不粗暴结束已经跑起来的主程序。

## 用法

```powershell
# 安装（默认找仓库里的 Debug 构建）
.\Install-Autostart.ps1

# 指定主程序 / 优先级，并立即启动
.\Install-Autostart.ps1 -AppPath "D:\Apps\NewDesktop\NewDesktop.exe" -Priority high -StartNow

# 额外开启守护（异常退出自动重启）
.\Install-Autostart.ps1 -Watch

# 卸载
.\Install-Autostart.ps1 -Uninstall
```

也可以双击 `安装开机启动.cmd` / `卸载开机启动.cmd`。

优先级可选：`high`（默认）、`aboveNormal`、`normal`、`realtime`。
`realtime` 只建议临时排查用，可能抢占输入和音频线程。

## 为什么不用管理员权限

NewDesktop 要 `SetParent` 到 explorer 的 `SHELLDLL_DefView`。如果主程序被提权，
两边完整性级别不同，UIPI 会挡掉窗口消息和拖拽（图标拖到资源管理器这类功能会坏）。
所以计划任务刻意用 `LeastPrivilege`，与 explorer 同级；"高优先级"靠进程优先级类实现。

## 文件

| 文件 | 作用 |
|---|---|
| `NewDesktop.Bootstrapper/Program.cs` | 启动器：等桌面、挂起启动、提优先级；`-Watch` 时守护 |
| `tools/autostart/Install-Autostart.ps1` | 发布 + 注册/删除计划任务 |
| `%LOCALAPPDATA%\NewDesktop\Autostart\` | 发布后的启动器 |
| `%LOCALAPPDATA%\NewDesktop\bootstrapper.log` | 启动器日志 |
