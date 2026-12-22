# 第三方说明与参考

- [ThinkBookFanControl](https://github.com/lhzlhz419/ThinkBookFanControl)：接口调查参考，其他机型的验证不代表本项目目标设备兼容。
- [ideapad-laptop-tb2024g6plus](https://github.com/ty2/ideapad-laptop-tb2024g6plus)：同系列硬件研究参考。
- [Intel Dynamic Tuning Technology](https://www.intel.com/content/www/us/en/support/articles/000102775/processors.html) 与 [Windows 事件跟踪](https://learn.microsoft.com/en-us/windows/win32/etw/event-tracing-portal)用于本机温度读数。
- Intel 的 [IPF 公共客户端接口](https://github.com/intel/dptf/blob/master/IPF/Sources/Common/ipf_core_api.h)、[应用回调定义](https://github.com/intel/dptf/blob/master/Common/esif_sdk_iface_app.h)与[公开角色权限表](https://github.com/intel/dptf/blob/master/IPF/Sources/ipfsrv/ipfsrv_authmgr.c)用于核对互操作参数。程序使用独立编写的 C# 调用代码，只请求读取温度。
- Windows、.NET Framework、Intel IPF 和 DTT、Lenovo WMI 与 NVIDIA 工具由对应权利人提供，本仓库不重新分发相关运行时、驱动或工具。

Lenovo、ThinkBook、NVIDIA 等名称及商标属于各自权利人。根目录 MIT 只适用于本项目有权授权的原创内容。
