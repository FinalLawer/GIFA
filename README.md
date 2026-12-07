# 原神跟跑助手 · GIFA

**项目主线已改用 C# / .NET 10 / WPF，后续功能在 `main` 上维护。** 原 JavaScript / Electron 版的源码与提交历史保留在 [`legacy-js`](https://github.com/FinalLawer/GIFA/tree/legacy-js)，旧标签和旧发行包不变。

GIFA 将 B 站攻略放在游戏上方的可穿透浮窗里，支持分 P 续播、快捷键、弹幕投影和小地图方位标记。启动器和浮窗控件是原生 WPF；官网播放、画质与登录继续由系统 WebView2 提供。

## 运行

- **安装版**：运行 Windows x64 安装程序，为当前用户安装；从开始菜单打开「GIFA C#」。安装版自带 .NET 10，与旧 Electron 版使用不同的程序目录及卸载项。升级或卸载不会删除 C# 的攻略进度、标定或登录目录。缺少 WebView2 时，安装器可尝试运行微软官方安装程序，也可先从微软网站手动安装再重试。
- **绿色版**：完整解压后双击 `GIFA-CSharp.exe`，将旁边的 `runtime` 文件夹一起保留。安装版和绿色版都需要 Windows 10 2004 或更新的 x64 系统与 [Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/#download)，不用另装 .NET；非自包含的开发构建才需要 .NET 10 Desktop Runtime。
- 在启动器输入 B 站视频链接、BV / av 号或 `b23.tv` 短链。「添加并播放」打开置顶浮窗，攻略进度按分 P 保存；网页登录与播放器使用 C# 版自己的 WebView2 配置。
- 默认组合键与旧 Electron 版不同：`Ctrl+Shift+F9` 播放/暂停，`Ctrl+Shift+F10` 显隐，`Ctrl+Shift+F11` 穿透；其他动作可绑定。系统占用恢复键时不会让浮窗进入不可操作的穿透状态。
- 设置保存到 `%LOCALAPPDATA%\GIFA-CSharp`，不可写时使用程序目录下的 `data`。可通过 `--data-dir` 指定独立空目录；不要复用 Electron 版的数据目录。未启用管理员权限时，游戏内按键表现仍需在本机验证。
- 点击启动器右上角关闭按钮，默认询问是退出程序还是隐藏到托盘。勾选「不再提醒，记住本次选择」会记住该行为，可在「浮窗设置 → 关闭启动器时」修改。隐藏到托盘不会停止播放。

## 构建与校验

需要 .NET 10 SDK 及 Windows 的 .NET Framework 4.x 编译器（用于 Xbox / Sony 轮询辅助程序）。从独立项目目录运行：

```powershell
.\Build.ps1 -Publish -Portable -Output ..\_preview\GIFA-CSharp-local
.\Pack.ps1 -PublishDirectory ..\_preview\GIFA-CSharp-local -Archive ..\_preview\GIFA-CSharp-local.zip
```

安装版另需 NSIS Windows x64 编译工具，使用 [安装器构建说明](Installer/README.md) 中的命令。`-Dotnet` 可指定 .NET SDK 可执行文件。通过 `--verify <尚不存在的 JSON 文件>` 可用隔离配置跑公开 B 站视频的桌面验收；不会改动正常账号数据。

## 迁移范围

| 模块 | 设计与边界 |
| --- | --- |
| 播放和登录 | Windows 原生窗口直接托管普通 WebView2，不走早期 WPF 原型的抓帧合成；保留官网画质、登录页与分 P。 |
| 启动器和输入 | 原生攻略队列、搜索筛选、续播、色调、托盘、快捷键配置；单键、侧键及临时倍速通过被动监听。 |
| 弹幕与字幕 | 原生绘制。弹幕使用公开弹幕数据；桌面字幕依赖 B 站视频页提供的字幕文本。 |
| 方位与手柄 | 识别输入来自视频，而非游戏窗口；支持按视频标定和分路显示。手柄保留已有 XInput / Sony 轮询后端及八方向圆盘，实体设备上仍需复测。 |
| 独立更新 | 只识别 C# 版发行标签和资产，不能用来安装 Electron 包。没有配置 C# 版发行公钥的本地构建不下载未经验证的包，不自动替换程序文件。 |

当前差异：方位标定支持视频区域放大预览和手动微调，暂未移植旧版的多帧自动定心；应用内更新目前止于校验下载，不自动替换安装。字幕未开启或网页不提供文字时，桌面字幕不会显示。

「浮窗设置 → 轻量网页渲染（试验）」默认关闭。打开后，浮窗只隐藏播放器外的推荐、评论等区域，不改变网页登录、视频画质、编解码或原生浮窗控件；可随时关闭，无需重开浮窗。

性能需在相同画质和游戏场景下对比，不能由包体大小或编程语言推断。独占全屏、已登录的高清流、游戏前台快捷键及实体手柄须分别验收。

项目沿用 [GPL-3.0-only](LICENSE) 许可；历史授权、原项目及第三方署名见 [NOTICE](NOTICE)。本项目与米哈游、哔哩哔哩无关联。
