# 0063 GitHub 仓库改名为 TIA_Portal_MCP_Workbench，两个旧名永不再用

- 状态：已采纳
- 日期：2026-12-30
- 决策者：维护者
- 置信度：高
- 相关：[ADR 0039](0039-repository-rename-never-reuse-old-name.md)（仓库名被本决定取代，旧名规则沿用）；[发布流程](../../manuals/release.md)

## 背景

[ADR 0039](0039-repository-rename-never-reuse-old-name.md) 把仓库命名为 `automation-engineering-workbench`。维护者 2026-12-30 在 GitHub 上把仓库改名为 `TIA_Portal_MCP_Workbench`，原地址由 GitHub 以 301 重定向到新地址。

已安装的版本把当时的仓库地址写在程序中，经重定向读取发布：4.0.0-rc.1 及更早的版本使用第一个旧名（以产品旧名 TIA Portal Openness MCP 命名、单词以下划线连接），4.0.0-rc.2 到 4.6.15 使用 `automation-engineering-workbench`。如果有人用其中一个旧名新建仓库，该名称的重定向立即失效，使用它的更新器会读不到发布，或读到新仓库发布的内容。

## 选项

1. 仓库改名，仓库内的地址不改，只依赖重定向：改动最少；发布工具用 POST 创建发布，POST 不一定跟随重定向，工作台读取发布页时也只读取一次重定向。
2. 仓库改名，所有有效地址改为新名，两个旧名都永不再用：新版本不依赖重定向；已安装的版本仍依赖旧名一直空着。

## 决定

采用选项 2。仓库为 `asckye/TIA_Portal_MCP_Workbench`，文档、更新检查、更新器、发布工具和工具默认参数中的有效地址同步改为新名。

两个旧名永不再用于 `asckye/` 下的新仓库、复刻或改名目标，以保留 GitHub 的重定向。仓库检查禁止现行文件引用任一旧地址。已发布的说明和历史记录中的旧地址不改写。

产品名称“自动化工程工作台 / Automation Engineering Workbench”不变。可执行文件 `TiaMcp.*`、安装包名、命名空间、插件 ID、MCP 服务名 `tia-portal` 和 SBOM 属性前缀 `automation-engineering-workbench:`（标识符，不是地址）也不变。

## 后果

- 正面：新版本直接访问新地址；旧网址、克隆地址和 API 地址经重定向继续可用。
- 负面与取舍：仓库名与产品名称不再一致。4.6.15 及更早的工作台在 GitHub API 不可用时改读发布页，只读取一次重定向，因此可能读不到最新版本，稍后重试即可。
- 后续工作：[发布流程](../../manuals/release.md)的准备环境一节写明这条规则。
- 验证方式：`check-repository` 报告两个旧地址的有效引用；更新检查测试覆盖两个旧名到新名的重定向。
