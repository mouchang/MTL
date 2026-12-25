# 打包发布

## 分支与推送

- 常规开发只推 `beta`；
- 正式版直接从本地在 `main` 上做发布提交并推送（可跟 tag），**不合并 `beta`**。

## 一键发布（GitHub Actions）

推送 `v*` tag 会自动完成：

1. `dotnet publish` 自包含发布（含 VC++ 运行库，见下）；
2. 安装 Inno Setup 6.7+ 并编译 `installer/MutsumiLauncher.iss`；
3. 打包便携版 `MutsumiLauncher-<版本>-portable.zip`；
4. 使用 `MTL_UPDATE_SIGNING_KEY` 签名并验证更新清单；
5. 创建/更新 GitHub Release，上传 `Setup.exe`、`portable.zip`、`update-manifest.json` 和 `update-manifest.sig`。

首次发布前必须配置内置公钥 `src/MutsumiLauncher/Assets/update-public-key.pem` 和 Actions Secret `MTL_UPDATE_SIGNING_KEY`（PKCS#8 PEM 私钥）。私钥只保存在仓库外，不得提交。
缺少密钥或签名失败会终止发布；不再提前删除已有 Release。

```bash
git tag v1.1.5
git push origin v1.1.5
```

修复版 tag 用 `vX.Y.Z-fix.N`（如 `v1.1.5-fix.1`）：按正式版发布，不走 beta 通道；版本排序把它排在 X.Y.Z 正式版之后。也可以在 Actions → Release → Run workflow 手动输入 tag。Release 标题由 tag 自动生成：
正式版 `MTL Release vX.Y.Z`，带 `-` 的 tag 走 beta 通道，标题为 `MTL Beta vX.Y.Z-beta.N`。

> 自动更新读取 `releases/latest`，发布资产的文件名必须包含 `Setup`。

## 手动打包（Inno Setup）

需要 .NET 10 SDK 与 Inno Setup 6.7+（`ISCC.exe`）。

```powershell
# 1. 自包含发布
dotnet publish src/MutsumiLauncher/MutsumiLauncher.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:Version=1.1.5 -p:DebugType=None -o dist\publish

# 2. 编译安装器（输出 dist\MutsumiLauncher-1.1.5-Setup.exe）
"C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DAPP_VERSION=1.1.5 installer\MutsumiLauncher.iss
```

安装器行为：

- 单文件、自包含，目标机器不需要 .NET 运行时；
- 启动时申请管理员权限，默认装到 `C:\Program Files\Mutsumi Launcher`；
- 自带 `uninstall.exe`，写入「应用和功能」，创建开始菜单 / 桌面快捷方式；
- 安装程序会在 `%TEMP%` 里解压临时文件，**系统临时目录必须可写**（`D:\Temp` 之类的自定义路径没有写权限会报错 5）；
- 安装包与启动器都需要管理员权限，安装时会在向导开头弹 UAC。

## 兼容性说明

精简版 Windows 常见启动失败原因与处理：

| 问题 | 处理 |
| --- | --- |
| 缺少 `vcruntime140.dll` / `msvcp140.dll` | 发布时会把 VC++ 运行库复制到程序目录（`CopyVCRuntime` target） |
| UAC 被关闭 / 非管理员 | 启动器与安装器都需要管理员权限，请右键“以管理员身份运行” |
| 游戏数据在 Program Files 不可写 | `GamePaths` 自动回退 `%APPDATA%\.mutsumi` |
| 启动失败但无提示 | 会在程序目录或 `%TEMP%` 写 `startup-error.log` 并弹窗 |

发布产物在 `dist/`，已被 `.gitignore` 忽略。