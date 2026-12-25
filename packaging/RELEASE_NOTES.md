# v0.5.0 · 四档自动联动与独立看护

适配 ThinkBook 16+ 2024（21LE，BIOS NJCN66WW）独显机型。Windows x64，未签名。

- 自动联动读取 Fn+Q 对应的联想用户档及 Windows 接电偏好。静音节能、智能平衡、高性能和极客采用各自的原厂参考表，逐扇低温最低目标均为 2200 RPM。可切回原厂平衡原表或自定义。
- 北京时间零点回平衡一次，之后可以手动切档。电池供电交回原厂。
- 联想后台换表只触发转速复核。确认停转后，低负载从非零最低指令 1500 / 1900 RPM 分扇恢复，约每两秒加 100 RPM。温度升高、请求变化或起转失败时结束缓升。
- 可选独立看护使用原厂电源计划设置暂停接电动态调度，也可能影响自动功耗分配。退出或健康心跳中断时还原。不修改联想驱动或 Windows 用户电源模式。

**安装**　下载主程序 ZIP 和 `SHA256SUMS.txt`。如需防冲突，同时下载同版 AC 策略 ZIP。校验后将 `Fan/FanCurve.exe` 和 `FanACPolicy/FanACPolicy.exe` 放在同一父目录。先运行策略包进行授权，再启动 Fan 接管。详见[策略安装和还原](https://github.com/xzk09164418-droid/thinkbook16plus-fan-control/blob/v0.5.0/POWER_POLICY.md)和[各档说明](https://github.com/xzk09164418-droid/thinkbook16plus-fan-control/blob/v0.5.0/CURVES.md)。

EC 控制电机。换表时仍可能出现短时零回读或过冲。请勿同时强行结束两个 EXE。
