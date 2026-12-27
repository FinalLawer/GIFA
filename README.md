# GIFA

GIFA 是面向所有玩家的 B 站视频浮窗。玩游戏时可以用置顶、鼠标穿透的浮窗看攻略、教程、实况或其他 B 站视频，支持分 P 续播、快捷键、弹幕与字幕。播放、画质和登录通过系统 WebView2 提供。

GIFA 最初是为原神攻略跟跑开发的，让玩家边玩边看攻略，随时暂停或回看。需要跟跑时，可以开启小地图方位标记，从适配的视频小地图识别攻略角色和镜头的朝向。

当前正式版使用 C# / .NET 10 / WPF，源码在 `main` 上维护。早期开发记录和原始贡献提交见 [`main-history` 提交历史](https://github.com/FinalLawer/GIFA/commits/main-history/)。原 JavaScript / Electron 版的源码和提交历史见 [`legacy-js`](https://github.com/FinalLawer/GIFA/tree/legacy-js)。

## 运行

- 运行 **Windows x64 安装程序**，为当前用户安装。安装后从开始菜单打开「GIFA」。安装版自带 .NET 10，有独立的程序目录和卸载项。升级或卸载会保留观看进度、标定和登录信息。WebView2 缺失或版本过旧时，可让安装器尝试运行微软官方安装程序，也可从微软网站手动安装。
- 使用**绿色版**时，完整解压后双击 `GIFA.exe`，将旁边的 `runtime` 文件夹一起保留。安装版和绿色版都需要 Windows 10 2004 或更新的 x64 系统与兼容的 [Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/#download)，不用另装 .NET。Windows 11 兼容绿色版随附 `WebView2Runtime`，请将它和其他程序文件一起解压到本地磁盘。
- 在启动器输入 B 站视频链接、BV / av 号或 `b23.tv` 短链。「添加并播放」打开置顶浮窗，观看进度按分 P 保存。网页登录与播放器使用 GIFA 独立的 WebView2 配置。
- 在「视频队列」点击「新建视频分类」，例如「终末地」，再从每条地图合集的详情中选择「放入分类」。在分类中新添加的视频会直接归入该分类。删除分类会把视频移到「未归类」，并保留观看进度。
- 「方位标定」的「视频布局」下拉框旁有「浮窗显示 UP 主切换」开关，默认开启。修改后即时生效并保存。
- 点击浮窗标题栏右上角的「最大化」，或双击标题栏空白处，可在当前屏幕的工作区内最大化；再次操作还原。关闭后重新打开浮窗时沿用上次普通窗口的位置和大小。
- 默认以普通权限启动。每套配置只在首次以普通权限打开时显示管理员提示；如果游戏内快捷键无效，可在「快捷键」页点击「以管理员身份重启」。这只对本次运行生效，Windows 可能要求确认。
- 启动器侧栏「辅助操作 → 原神 → 自动剧情」默认关闭，开启后可独立于视频浮窗运行。原神处于前台时快速按空格推进键鼠对白，依次优先选择任务感叹号、橙色文字、最上方的普通选项，仅出现 F 交互提示时自动按 F。游戏画面至少需要 960 × 540。
- 「浮窗设置 → 全屏弹幕投影」开启后，可调整「弹幕覆盖高度」：从屏幕顶部起覆盖 10%–100%，默认 62%。当场生效并记住设置；可显示的行数随屏幕和字号变化。
- 用浮窗的倍速按钮或 B 站播放器的倍速菜单设置常规倍速，切分 P 或重新打开程序时沿用。长按加速松开即恢复常规倍速，不会改写它。
- 沉浸模式保留 B 站正在显示的字幕。「底部字幕」另将可用文字投影到浮窗所在屏幕的底部；若网页字幕关闭且有可用语言，会尝试开启一条。无字幕或需要登录才能使用时不会显示；关掉投影不会关闭网页字幕。
- 默认组合键与旧 Electron 版不同：`Ctrl+Shift+F9` 播放/暂停，`Ctrl+Shift+F10` 显隐，`Ctrl+Shift+F11` 穿透；其他动作可绑定。系统占用恢复键时不会让浮窗进入不可操作的穿透状态。
- 为延续已有登录和设置，内部数据目录仍为 `%LOCALAPPDATA%\GIFA-CSharp`，不可写时使用程序目录下的 `data`。可通过 `--data-dir` 指定独立空目录；不要复用 Electron 版的数据目录。未启用管理员权限时，游戏内按键表现仍需在本机验证。
- 启动失败时，可以在 Windows 的「运行」窗口输入 `%TEMP%\GIFA-startup.log` 查看本次启动记录。缺少 WebView2 时仍可打开启动器。播放和登录需要安装 [Microsoft WebView2 Evergreen x64](https://developer.microsoft.com/microsoft-edge/webview2/#download)。
- 点击启动器右上角关闭按钮，默认询问是退出程序还是隐藏到托盘。勾选「不再提醒，记住本次选择」会记住该行为，可在「浮窗设置 → 关闭启动器时」修改。隐藏到托盘不会停止播放。

## 构建与校验

需要 .NET 10 SDK 及 Windows 的 .NET Framework 4.x 编译器（用于 Xbox / Sony 轮询辅助程序）。从独立项目目录运行：

```powershell
.\Build.ps1 -Publish -Portable -Output ..\_preview\GIFA-local
.\Pack.ps1 -PublishDirectory ..\_preview\GIFA-local -Archive ..\_preview\GIFA-local.zip
```

安装版另需 NSIS Windows x64 编译工具，使用 [安装器构建说明](Installer/README.md) 中的命令。`-Dotnet` 可指定 .NET SDK 可执行文件。通过 `--verify <尚不存在的 JSON 文件>` 可用隔离配置跑公开 B 站视频的桌面验收；不会改动正常账号数据。`node --test Tests/video-bridge.test.js Tests/playback-feedback.test.js` 可离线回归倍速、沉浸字幕和分 P 跳转。

## 迁移范围

| 模块 | 设计与边界 |
| --- | --- |
| 播放和登录 | Windows 原生窗口直接托管普通 WebView2，不走早期 WPF 原型的抓帧合成；保留官网画质、登录页与分 P。 |
| 启动器和输入 | 原生视频队列、搜索筛选、续播、色调、托盘、快捷键配置。单键、侧键及临时倍速通过被动监听。 |
| 弹幕与字幕 | 原生绘制。弹幕使用公开弹幕数据；桌面字幕依赖 B 站视频页提供的字幕文本。 |
| 方位与手柄 | 识别输入来自视频，而非游戏窗口；支持按视频标定和分路显示。手柄保留已有 XInput / Sony 轮询后端及八方向圆盘，实体设备上仍需复测。 |
| 软件更新 | 只识别正式版发行标签和资产，不会混用旧 Electron 发行。没有配置发行公钥的本地构建不下载未经验证的包，也不自动替换程序文件。 |

当前差异：方位标定支持视频区域放大预览和手动微调，暂未移植旧版的多帧自动定心；应用内更新目前止于校验下载，不自动替换安装。字幕未开启或网页不提供文字时，桌面字幕不会显示。

「浮窗设置 → 轻量网页渲染（试验）」默认关闭。打开后，浮窗只隐藏播放器外的推荐、评论等区域，不改变网页登录、视频画质、编解码或原生浮窗控件；可随时关闭，无需重开浮窗。

性能需在相同画质和游戏场景下对比，不能由包体大小或编程语言推断。独占全屏、已登录的高清流、游戏前台快捷键及实体手柄须分别验收。

项目沿用 [GPL-3.0-only](LICENSE) 许可；历史授权、原项目及第三方署名见 [NOTICE](NOTICE)。本项目与米哈游、哔哩哔哩无关联。

## 历史贡献者

感谢参与早期开发、测试和反馈的志愿者。

- **shaohuailin** 提供了手柄控制圆盘的初始实现。[GitHub 主页](https://github.com/shaohuailin) · [PR #2](https://github.com/FinalLawer/GIFA/pull/2) · [原始提交](https://github.com/FinalLawer/GIFA/commit/359e08f)
- **beiji321** 提供了全屏弹幕投影、底部字幕及快捷键与窗口行为改进。[GitHub 主页](https://github.com/beiji321) · [PR #4](https://github.com/FinalLawer/GIFA/pull/4) · [PR #6](https://github.com/FinalLawer/GIFA/pull/6) · [PR #7](https://github.com/FinalLawer/GIFA/pull/7) · [整合记录](https://github.com/FinalLawer/GIFA/commit/35742f3)
