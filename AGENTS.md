# 屏桥项目

- 项目开发与留存根目录为 `E:\AIcode\ScreenBridge`。在本目录修改源码、运行测试、打包并整理交付物。旧路径只作为迁移备份。
- `host/` 是 Windows 客户端与测试，`receiver/` 是 Debian 接收端，`docs/design-v1.2.md` 是设计源文档。每次增加或变更需求时更新设计文档，并在发布后同步交付区里的副本和对应验收记录。
- `outputs/` 根部存放当前已验收的 Windows 安装包、Debian 软件包、安装镜像与现行文档，历史版本与旧版说明归档在 `outputs/archive/`。构建必需的固定载荷存放在 `assets/`，上游源码快照存放在 `upstream/`，构建候选与临时中间产物存放在 `work/`。现有工具链继续由 `D:\Dev\DEV_ENV_MANIFEST.json` 管理。
- GitHub Release 说明和本地发布／验收记录使用简体中文及 English，中文在前。两个版本覆盖相同的变更、下载用途、兼容性和验证范围。附件名、链接和校验值可以共用。发布前按实际出包和测试情况更新 `docs/release-notes.md`。
- `scripts/Build-ScreenBridge.ps1 -Target Verify` 运行 Windows 和 Go 测试。`-Target All` 在 `work/builds/` 下生成候选包。对真实设备的升级与显示驱动变更另行执行。
- 每次改动和复核都使用 `agy` CLI 独立审查，与本地审查交叉核对。在 `work/agy-review/` 留存对应结果，并在候选包验收记录中注明共识、分歧及处理情况。传入与变更相关的源码和设计摘录，凭据、私钥及运行态配置留在本机。
- Sunshine、Moonlight 源码及其固定版本补丁用于可重复构建。接收端认证配置、配对凭据和测试私钥存放在运行环境中，发布产物和项目归档里无需写入这些文件。
- **【严禁提交】** 项目根目录下的 `.secrets-DO-NOT-COMMIT/`（内含 Ed25519 发布签名私钥 `release-signing.key`）仅作本机统一留存与离线签名使用，已受 `.gitignore`、本地 `pre-commit` 钩子与 CI 检查三重拦截——任何时候严禁 `git add -f`、严禁打印私钥内容、严禁打包进发布产物或外发归档。
