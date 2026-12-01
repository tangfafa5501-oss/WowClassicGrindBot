# HANDOFF

## 1. 我们在做什么
部署 tangfafa5501-oss/WowClassicGrindBot 到本目录，目标客户端 E:\World of Warcraft\_forever_\wow.exe，通过 E:\World of Warcraft\World of Warcraft Launcher.exe 启动。

## 2. 完成了什么
2026-11-05 (Asia/Taipei)：克隆 dev c5bc4fb614b2054f10b1b377581d39fcb205c2fa，子模块 DotRecast eae9562f4d2cd238294be7a3b5afd3a42190d3d3。SDK 10.0.100 安装于 D:\Codex\toolchains\dotnet10；BlazorServer Release 构建退出码 0，199 警告、0 错误。新增 start-local.bat，使用该 SDK 启动，监听 127.0.0.1:5000。启动过游戏登录器，检测到 Battle.net 进程。

## 3. 卡在哪里
客户端 1.60.1.70790，项目 README 支持列表未列此版本；兼容性未知。游戏尚未运行或登录，插件安装、色块校准、导航、网页和实机机器人均未验证。无游戏进程启动 BlazorServer 报 Unable to find any running World of Warcraft process，并不断重试；测试进程已停止。未选择导航网格，避免猜测版本。

## 4. 下一步计划
1. 通过登录器启动客户端，用户登录角色，核对进程及客户端实际类型。
2. 在明确客户端兼容性后，使用 start-local.bat 启动并完成网页插件配置、色块校准；确认本地服务实际监听地址。
3. 根据已确认类型选择导航数据，进行安全、可停止的短时机器人实机验证。

## 5. 碰到哪些问题
构建 NuGet 报告 SixLabors.ImageSharp 3.1.12 多项中/高危漏洞；未更改上游依赖。系统 dotnet 只有运行时，原 run.bat 不能发现 D 盘单独安装的 SDK。SDK 安装脚本使用了系统默认临时目录。

## 6. 如何避免再次出现
不要把构建成功当作实机可用；不猜测 1.60 对应网格或写入游戏插件。游戏输入必须由项目机器人执行，未知状态停止。源码仓库原有文件未改；本交接和 start-local.bat 为未跟踪文件，构建产物通常被忽略。
