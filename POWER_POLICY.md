# 接电防冲突策略包

适配 ThinkBook 16+ 2024，机型 21LE、BIOS NJCN66WW、Lenovo Dispatcher 3.2.0.37、Windows 11 x64。程序由社区独立编写，未签名。包内没有联想二进制文件、固件、驱动、INF、证书或个人配置。

## 安装

1. 从同一个 Release 下载主程序包、策略包和 `SHA256SUMS.txt`，使用 `Get-FileHash -Algorithm SHA256` 核对两个 ZIP。
2. 从旧版托盘恢复自动并退出。在自己信任的固定目录下建立两个同级文件夹。主程序放在 `Fan/FanCurve.exe`，独立看护放在 `FanACPolicy/FanACPolicy.exe`。请勿把两个 EXE 混放或跨版本配对。
3. 硬件看护在主程序接管时自动启动，无需授权修改电源设置。仅当需要暂停联想接电动态调度时，双击 `FanACPolicy.exe`，确认安装。程序先检查机型、BIOS 和已签名的 Dispatcher，随后只保存本用户的启用选择。仅安装或仅启动监测时，保留联想动态调度。
4. 启动 `FanCurve.exe`，选择接电策略并开始接管。若已在接管，请先恢复自动再重新接管。Fan 会核对独立看护的 SHA-256。文件不匹配时，内置看护仍负责风扇异常恢复，电源策略不接管。

不需要卸载原厂组件。没有新增服务、驱动或计划任务。Windows 的 AC/DC 模式仍由用户设置，电源策略包不代替 Fn+Q。

## 控制权和恢复

[机型说明书中的操作模式](https://content.etilize.com/User-Manual/1082327899.pdf#page=37)说明自动平衡模式会随任务动态切换。部分切换会让 EC 重新装载风扇表，清除手动转速。联想风扇表编号和用户选择的电源档是不同信号。

此版本使用原厂 INF 在 Windows 平衡电源计划中注册的 **Lenovo Process Management** 开关。其 GUID 为 `6475d9c7-367e-4832-bce2-4c28b9d7e126`。接电侧原值为 1 时，独立看护仅在收到有效温控心跳并确认已接管后，将此项 AC 值设为 0，暂停 Dispatcher 的动态调度。这还可能改变联想的自动功耗调节。电池值、Windows 用户偏好及活动计划的 GUID 保持不变。智能模式内部表 2 可能让 CPU 供电测温返回占位值，此时推迟首次暂停，等待切出该表。

- 身份检查使用本次会话的独立事件、原始进程句柄和实际硬件接管标记。普通附加测速、单独打开安装程序或仅存在同名进程均不能续期。
- 接电调速期间，如果主程序约 3 秒没有完成新的调速周期，或主动报告采样异常，看护将独立请求双扇最高转速并复查反馈。此时看护只能在双扇达标后维持已有的策略授权，不会新建接管。约 5 秒没有有效的控制或看护反馈时，撤销临时 AC 改动。
- 手动恢复、退出、供电中断、电池、休眠时，恢复联想动态调度和固件调速。主进程异常退出时，接电情况下会复查温度与双扇，散热未确认时告警并保留恢复标记。
- 看护正常还原后退出。看护意外结束时，主程序尝试重新启动。独立看护缺失或版本不符时使用内置看护，内置看护同样具备满速保护功能。只保留内置看护时，按进程名结束所有 FanCurve 进程会同时失去看护。
- 活动期间 AC 设置需保持为 0，防止 Windows 重新应用电源计划时意外开启动态切换。若两个 EXE 同时被强制终止或异常断电，进程无法当场执行还原。下次启动 Fan 会检查未完成的还原标记。也可运行下方还原命令并再次确认状态。请勿手动删除运行期间的标记。

## 状态与移除

在策略包目录的 PowerShell 中执行。双击程序也可切换启用状态。

```powershell
.\FanACPolicy.exe --status
.\FanACPolicy.exe --install
.\FanACPolicy.exe --restore
```

状态命令显示的是电源设置授权和占用状态。即使未授权修改电源设置，已配对的独立进程也可以提供硬件保护。正常待机时 `Held = False`。接管成功后 `Held = True`，接电动态调度值为 0。恢复时该值回到 1。若本机原本已禁用该选项，程序不会取得该选项的所有权。

移除前先从托盘恢复自动并退出 Fan，再执行 `--restore`。确认还原后可删除策略程序。该命令只移除本工具的策略授权和未完成的策略改动，主程序的曲线单独保留。

[Windows 驱动目录签名规则](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/catalog-files)要求安装文件与签名一致。此包通过 [PowerWriteACValueIndex](https://learn.microsoft.com/en-us/windows/win32/api/powersetting/nf-powersetting-powerwriteacvalueindex) 和 [PowerSetActiveScheme](https://learn.microsoft.com/en-us/windows/win32/api/powersetting/nf-powersetting-powersetactivescheme) 调整厂商公开注册的设置。未修改签名包或系统签名验证。
