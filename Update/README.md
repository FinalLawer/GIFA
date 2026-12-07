# GIFA-CSharp 更新

在「设置 → 软件更新 · C# 版」可手动检查 [官方 GitHub Releases](https://github.com/FinalLawer/GIFA/releases?q=GIFA-CSharp)。只识别同仓库中 `csharp-vX.Y.Z` 标签的非草稿、非预发行版本和对应 `GIFA-CSharp-X.Y.Z-win-x64.zip`。不会回退版本，也不会使用 Electron 的标签、签名清单或安装包。当前构建不附带受信公钥：只能检查并打开发布页手动下载。始终选择 C# 版 ZIP，退出后解压到新目录，不要覆盖 Electron 或已有程序目录。

## C# 发布约定

- C# 正式发行使用 `csharp-vX.Y.Z` 标签和含 `GIFA-CSharp` 的标题，保持 Electron 原有标签与附件不变。旧 JS 更新器仍读取 GitHub 的 Latest Release，因此同仓库的 C# 发行不要设为 Latest。Windows 安装程序和自包含绿色包通过发行页面手动获取；应用内校验下载只接受上述命名及大小限制内的独立 ZIP。
- 可选的验证下载需要独立 C# RSA 公钥（2048–4096 位、指数 65537）。把公钥的 DER SubjectPublicKeyInfo 原样 Base64 编入 [ReleaseUpdates.cs](ReleaseUpdates.cs#L24) 中的 `PinnedPublicKey`，通过已受信的 C# 构建分发；不从文件、环境或 GitHub 载入信任根，不复用 Electron 密钥。私钥只由发布端持有。
- 同一正式版上传 `GIFA-CSharp-update.json`。它是 UTF-8 JSON，字段只有 `payload` 和 `signature`（均为标准 Base64）。`payload` 表示 UTF-8 JSON 的原始字节，包含且仅包含 `schema`（整数 `1`）、`product`（`GIFA-CSharp`）、`version`（无前缀的 `X.Y.Z`）、`name`（严格匹配 ZIP 名）、`size`（最终 ZIP 字节数，最多 64 MiB）和 `sha256`（小写十六进制）。`signature` 是对这些原始字节的 RSA PKCS#1 v1.5/SHA-256 签名；清单最多 64 KiB。签名后不得重新构建同名资产。
- 仅在用户选择保存目录后重新检查发行与签名，然后下载并校验完整 ZIP，再保存为新文件。不会覆盖文件、解压、执行或安装下载内容，也不会退出或重启应用。

本版不支持应用内安装或更新器交接。未来需另定 C# 安装形态、程序文件边界和权限模型，另行发布可信的独立帮助程序；其必须在用户明确确认后重验清单与暂存字节，在受保护的本地路径核对应用进程/目录身份，等待正常退出并提供失败恢复。Electron 更新器依赖 NSIS 注册、Electron 文件布局和 `GIFA.exe`，不能直接复用。

离线测试（.NET 10 SDK；仅使用内存模拟 HTTP 和临时测试密钥）：`dotnet run --project Update/.tests/Update.OfflineTests.csproj`。
