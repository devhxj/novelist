# 发布与打包

[开发环境](../build-setup.md) · [验收要求](../architecture/05-development-roadmap-and-acceptance-gates.md) · [更新记录](release-notes.md)

[Release 工作流](../../.github/workflows/release.yml) 在 Windows x64、Linux x64 和 macOS x64 原生 CI 宿主上构建发行包。Windows 使用 [Package.cs](../../scripts/Package.cs) 生成 NativeAOT 安装程序和四个便携包，Linux 与 macOS 使用 [PackageUnix.cs](../../scripts/PackageUnix.cs) 生成自包含的 CoreCLR 发行包。各平台验证通过后汇总到同一个 Release 和 `sha256sums.txt`。以下命令从仓库根目录运行。

## Windows x64 原生发布

使用 .NET 11 SDK、Visual Studio 的「使用 C++ 的桌面开发」工作负载、MSVC x64 工具和 Windows SDK。构建脚本使用 Git Bash，模型准备需要 `curl` 及 `sha256sum` 或 `shasum`。先完成[本地还原、构建与测试](../build-setup.md)。

```bash
bash scripts/novelist-publish.sh win-x64
```

[发布脚本](../../scripts/novelist-publish.sh) 先在暂存目录生成文件，附带 `LICENSE` 和 `NOTICE`，成功后**替换整个输出目录**。默认位置为 `build/bin/novelist/`。只把 `PUBLISH_DIR` 指向专用构建目录。交付时保留可执行文件旁的原生库和资源。

Windows x64 的 Release 原生编译选项统一在[桌面项目](../../src/Novelist.App/Novelist.App.csproj)中设置。常规发布、安装程序和便携包均默认使用 `OptimizationPreference=Size`，合并相同方法体，保留异常堆栈和中文资源。

| 选项 | 行为 |
|---|---|
| `NATIVE_AOT` | 脚本对 `win-x64` 默认设为 `1`，其他目标默认 `0`。显式启用时必须传 RID。 |
| `BUNDLE_BGE_SMALL` | `win-x64` 默认设为 `1`，调用[模型脚本](../../scripts/novelist-bge-small.sh)校验中文 Small INT8 和词表并附许可。设为 `0` 可跳过该模型，其他原生库仍可能随包发布。 |
| `VERSION` | 可选的 MinVer 版本覆盖值，省略标签前缀 `v`。安装程序脚本在未指定时自行解析版本。 |
| `CONFIGURATION`、`NO_RESTORE` | 默认 Release。只有已为相应 RID 和发布模式还原时才使用 `NO_RESTORE=1`。 |

需要对照 CoreCLR 时使用独立目录。

```bash
NATIVE_AOT=0 PUBLISH_DIR=build/bin/novelist-coreclr bash scripts/novelist-publish.sh win-x64
```

### 自检

在 PowerShell 中等待进程退出并核对退出码。发布日志要检查 IL 裁剪和动态代码告警。Windows 原生产物中应有 `novelist.exe`，不应出现 `Novelist.App.dll` 或 `coreclr.dll`。

```powershell
foreach ($arguments in @('--smoke-test', '--smoke-test --software')) {
    $app = Start-Process -FilePath build/bin/novelist/novelist.exe -ArgumentList $arguments -WindowStyle Hidden -PassThru -Wait
    if ($app.ExitCode -ne 0) { throw "Desktop smoke test failed ($($app.ExitCode))" }
}
```

[DesktopSmokeTest](../../src/Novelist.App/Desktop/DesktopSmokeTest.cs) 在临时工作区验证启动、存储、Git、拆章、画像查询、作者包增量更新与重装、整章创作和审批写入。对话使用模拟模型，不启动 agy。随包提供 BGE Small 时，还会运行本地模型和 sqlite-vec 检索。

### 安装包和便携包

在 Windows 上安装 Git Bash、7-Zip 和 Inno Setup 6。便携版 Inno Setup 可放在 `build/runtime/tools/inno/`。若工具安装在自定义位置，可将环境变量 `GIT_BASH`、`SEVEN_ZIP`、`ISCC_PATH` 分别设为可执行文件的路径。传入不带 `v` 的版本号。

```sh
dotnet run --file scripts/Package.cs -- 1.2.3
```

[打包工具](../../scripts/Package.cs) 在独立的临时目录执行一次 NativeAOT 发布，核对主程序版本和依赖，解压核心包做启动自检。补齐运行库和模型后、单独解压完整包后，分别与发布目录逐文件比对 SHA-256 并运行软件渲染自检。安装程序使用同一份发布目录和 [Inno Setup 配置](../../build/package/windows/setup.iss)。通过检查后将以下文件和 `sha256sums.txt` 写入 `build/dist/v1.2.3/`。

| 文件名 | 使用方法 |
|---|---|
| `novelist-v1.2.3-windows-amd64.exe` | 安装完整版，包含本地检索运行库和模型 |
| `novelist-win-x64-aot-full.7z` | 直接解压整个目录，包含以下三部分 |
| `novelist-win-x64-aot-core.7z` | 主程序、SQLite、sqlite-vec 和 libgit2，可独立启动 |
| `novelist-win-x64-aot-onnx-runtime.7z` | 将 ONNX 运行库解压到核心包同一目录 |
| `novelist-win-x64-aot-bge-small-zh.7z` | 将 Small 模型、词表和许可按原目录结构合并到上面两部分 |

仅构建安装程序时，运行 `VERSION=1.2.3 bash scripts/novelist-package-windows.sh`，输出到 `build/dist/`。安装程序编译、自检与实际安装是三个不同的验证步骤。

## 其他平台

Linux x64 提供 AppImage 和 `.tar.gz`，macOS x64 提供 DMG 和包含 `Novelist.app` 的 `.tar.gz`。两者均包含 .NET 运行时、本地中文检索运行库和模型。Linux CI 使用 Ubuntu 24.04 和 Xvfb 执行真实窗口冒烟，macOS CI 使用 Intel 宿主执行冒烟。

在对应的原生宿主上执行下列命令，会构建、校验压缩包内容并对解包或挂载后的应用做软件渲染自检。Linux 需要图形会话或 Xvfb，macOS 需要可用的桌面会话。

```bash
dotnet run --file scripts/PackageUnix.cs -- 1.2.3 linux-x64
dotnet run --file scripts/PackageUnix.cs -- 1.2.3 osx-x64
```

产物保存在 `build/dist/v1.2.3/`。Linux 压缩包解压后运行 `publish/novelist --desktop`。macOS 将 `Novelist.app` 拖到「应用程序」后打开。macOS 使用本地签名，尚未配置 Apple 开发者签名和公证，首次运行可能需要在系统「隐私与安全性」中允许。Apple Silicon Mac 可通过 Rosetta 运行 x64 包，原生 ARM64 和 Linux ARM64 尚未加入发行矩阵。

[桌面项目](../../src/Novelist.App/Novelist.App.csproj) 按目标 RID 或当前操作系统选择平台后端。以下示例分别在相应的原生宿主上执行。带 RID 默认自包含，不传 RID 时依赖目标机器的 .NET 运行时。非 Windows 目标如需避免复制本机缓存的模型目录，显式指定 `BUNDLE_BGE_SMALL=0`。

```bash
BUNDLE_BGE_SMALL=0 bash scripts/novelist-publish.sh linux-x64
bash build/package/linux/build-appimage.sh 1.2.3
```

```bash
BUNDLE_BGE_SMALL=0 bash scripts/novelist-publish.sh osx-x64
bash build/package/macos/build-dmg.sh 1.2.3
```

Linux 脚本需要 appimagetool，macOS 脚本使用 hdiutil。两个包装脚本读取上一步发布目录。上面的手动发布命令仅包装产物，完整验证使用 `PackageUnix.cs`。

## 发布到 GitHub

1. 核对 `git status` 和 `git log master..dev --format=full`，向维护者确认发布范围。以 `master` 为目标创建 PR，英文标题不超过 60 字符，正文包含 Summary 和 Test plan。合并保留完整提交历史及 `dev` 分支，采用 `--no-ff`。
2. 检查最近标签。手动运行 Release 时选择待发布提交，输入 `1.2.3` 或 `v1.2.3`，按需选择草稿或预发布。也可推送指向目标提交的 `vMAJOR.MINOR.PATCH` 标签，允许预发布后缀。带后缀的版本会标为预发布。
3. 工作流在三个原生平台打包并自检，发布任务下载产物后再次校验 SHA-256。已有版本从该标签的应用源码构建，工作流和打包工具使用所选工作流提交。补发已有版本时保留标签和 Windows 附件，仅添加缺失产物并合并校验清单，已有同名文件必须逐字节一致。新版本标签指向本次选择的应用提交。
4. 在 `docs/releases/notes/v版本号.md` 编写中文发布说明，概括新增功能、问题修复、验证结果和下载选择，随待发布提交一起推送。工作流优先将该文件作为 GitHub Release 正文，文件缺失或为空时回退到 GitHub 自动生成的说明。发布后核对正文、三平台下载包和校验值。同步[更新记录](release-notes.md)及两个首页的最新日期块。

## 更新检查

[项目属性](../../src/Novelist.App/Novelist.App.csproj) 默认关闭自动检查，端点为空，超时为 5,000 毫秒。构建时可配置 `NovelistUpdateCheckEndpointUrl`、`NovelistUpdateChecksEnabledByDefault` 和 `NovelistUpdateCheckTimeoutMs`。用户可在「设置 → 通用设置」配置检查端点、启用启动检查或清除忽略的版本。
