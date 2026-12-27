# GIFA 软件更新

在「设置 → 软件更新」可手动检查 [官方 GitHub Releases](https://github.com/FinalLawer/GIFA/releases?q=csharp-v)。当前构建不附带受信公钥，只能检查更新并打开发布页手动下载。正式版 ZIP 名为 `GIFA-X.Y.Z-win-x64.zip`。退出 GIFA 后，可以将 ZIP 解压到现有 GIFA 绿色版目录并替换同名文件，或用安装程序覆盖已注册的安装目录。保留 ZIP 里没有的其他文件和数据。

## 正式版发布约定

- 发行标题使用 `GIFA vX.Y.Z`。为与 Electron 历史发行区分，更新通道仍使用 `csharp-vX.Y.Z` 标签，只识别非草稿、非预发行版本，不会降级。旧更新器仍读取 GitHub 的 Latest Release，因此不要把同仓库的正式版设为 Latest。安装程序和自包含绿色包从发布页手动获取；应用内校验下载只接受上述 ZIP 名称及大小限制。
- 可选的验证下载需要独立 RSA 公钥（2048–4096 位、指数 65537）。把公钥的 DER SubjectPublicKeyInfo 原样 Base64 编入 [ReleaseUpdates.cs](ReleaseUpdates.cs#L25) 中的 `PinnedPublicKey`，通过已受信的构建分发；不从文件、环境或 GitHub 载入信任根，不复用 Electron 密钥。私钥只由发布端持有。
- 同一正式版上传 `GIFA-update.json`。它是 UTF-8 JSON，字段只有 `payload` 和 `signature`（均为标准 Base64）。`payload` 表示 UTF-8 JSON 的原始字节，包含且仅包含 `schema`（整数 `1`）、`product`（内部更新身份 `GIFA-CSharp`）、`version`（无前缀的 `X.Y.Z`）、`name`（严格匹配 ZIP 名）、`size`（最终 ZIP 字节数，最多 64 MiB）和 `sha256`（小写十六进制）。`signature` 是对这些原始字节的 RSA PKCS#1 v1.5/SHA-256 签名；清单最多 64 KiB。签名后不得重新构建同名资产。
- 仅在用户选择保存目录后重新检查发行与签名，然后下载并校验完整 ZIP，再保存为新文件。不会覆盖文件、解压、执行或安装下载内容，也不会退出或重启应用。

本版不支持应用内安装或更新器交接。旧 Electron 更新器不能用于正式版。

离线测试（.NET 10 SDK；仅使用内存模拟 HTTP 和临时测试密钥）：`dotnet run --project Update/.tests/Update.OfflineTests.csproj`。
