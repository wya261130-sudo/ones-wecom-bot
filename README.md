# ONES 企微定时推送助手 (`ones-wecom-bot`)

基于 **企业微信群「消息推送」Webhook** 与 **ONES 私有化/云端筛选器视图** 的桌面多任务定时推送工具。

采用纯原生 C#（WinForms）编写，利用 Windows 系统自带的 `.NET Framework 4.x` 编译为 **不足 100 KB 的单文件独立 EXE**，零外部依赖，无需安装 Node.js、Python 或额外运行时，开箱即用。

---

## ✨ 核心特性

- **零依赖单文件 EXE**：单文件约 `98 KB`，Windows 10 / 11 双击即用，可直接分享给团队成员。
- **自动同步 ONES 网页端视图**：填入 ONES 服务地址、邮箱与密码即可一键读取个人筛选器视图（`user_filter_views`），自动转换视图中保存的筛选条件与排序规则，并支持登录后自动识别 `TeamUUID`。
- **多任务独立调度**：
  - 每条推送任务独立配置 **目标群 Webhook**、**推送类型**、**ONES 视图**、**执行频率** 与 **多个推送时间点**（如 `10:00, 18:00`）。
  - 支持 **按周循环**（如仅工作日、每周五、每天）与 **指定日期单次触发**。
- **3 种推送内容模式**：
  1. **ONES 人员汇总**：按负责人聚合统计未完成工作项的 `剩余 ｜ 逾期 ｜ 未排期`，超出企业微信 4096 字节限制时自动安全分片续接。
  2. **ONES 排期明细（按人）**：按负责人分组列出每条未完成单据的 `#编号 标题` 直达链接与 `计划开始 ~ 计划结束`，支持勾选 **「仅展示未排期项」** 用于排期巡检与催办。
  3. **自定义消息**：用于周报提醒、站会提醒、发版通知等固定文案推送，支持附带链接与 **`@所有人`**（纯自定义消息任务无需配置 ONES 账号即可独立使用）。
- **轻量纯净、关窗即停**：内置秒级倒计时调度器，实时显示下一次触发任务与剩余时间，不写入 Windows 系统计划任务，关闭窗口即自动停止所有定时推送。

---

## 🚀 快速使用

### 方式一：直接下载单文件 EXE（推荐）

1. 前往 [GitHub Releases](https://github.com/wya261130-sudo/ones-wecom-bot/releases) 下载最新的 `ONES企微推送助手.exe`。
2. 双击启动程序：
   - 若需推送 ONES 视图：在顶部填写 **ONES 服务地址**（如 `https://ones.example.com`，也可直接粘贴任意 ONES 页面链接自动识别）、**登录邮箱** 与 **密码**，点击 **「登录并刷新视图」**。
   - 点击 **「+ 新增推送任务」**（或双击列表已有任务），选择任务类型、填入企业微信群机器人的 Webhook 地址（可点击「测试 Webhook」即时验证）、选择 ONES 视图或填写自定义文案、设置周期与时间点后保存。
3. 在列表中勾选需要启用的任务，点击 **「预览选中任务」** 可在下方日志框直接预览生成的 Markdown 内容（不发群），确认无误后点击 **「启动定时推送」** 即可。

### 方式二：从源码一键编译（无需安装任何开发工具）

只需在任意 Windows 10 / 11 电脑打开 PowerShell 执行内置编译脚本（调用系统自带的 `.NET Framework 4.x csc.exe`）：

```powershell
powershell -ExecutionPolicy Bypass -File .\native\build-exe.ps1
```

编译完成后产物输出至 `dist\ONES企微推送助手.exe`。

---

## 📋 推送效果示意

### 1. ONES 人员汇总
```markdown
### 📊 迭代未完成工作项
> 更新时间：2026-12-14 10:00
> 合计：剩余 **12** ｜ 逾期 **2** ｜ 未排期 **3**

- **张三**：剩余 **5** ｜ 逾期 **1** ｜ 未排期 **2**
- **李四**：剩余 **4** ｜ 逾期 0 ｜ 未排期 **1**
- **王五**：剩余 **3** ｜ 逾期 **1** ｜ 未排期 0

🔗 [查看 ONES 原视图](https://ones.example.com/project/#/workspace/team/xxx/filter/view/yyy)
```

### 2. ONES 排期明细（按人）
```markdown
### 📅 迭代未完成工作项（排期明细）
> 更新时间：2026-12-14 10:00
> 共 **12** 项（未排期 **3** 项）

**张三**（2 项｜未排期 1）
- [#1024 优化筛选器视图同步逻辑](https://ones.example.com/project/#/team/xxx/project/ppp/task/ttt) ｜ 未排期
- [#1018 修复分页分片边界问题](https://ones.example.com/project/#/team/xxx/project/ppp/task/ttt2) ｜ 排期 12-14 ~ 12-16
```

---

## 💻 命令行参数（可选）

除图形界面外，`ONES企微推送助手.exe` 也支持命令行静默执行首个已启用任务（适合接入外部调度器或 CI）：

```powershell
# 本地拉取并预览生成的消息内容（写入日志，不发送到企微群）
.\dist\ONES企微推送助手.exe --dry-run

# 立即拉取并推送一次首个已启用任务
.\dist\ONES企微推送助手.exe --run

# 发送企业微信 Webhook 连通性测试消息
.\dist\ONES企微推送助手.exe --test-wecom
```

---

## 📂 数据存储与目录结构

### 运行时配置隔离
程序不会在源码或 EXE 中打包任何个人配置，默认将配置与运行日志保存在当前 Windows 用户目录下：
- 配置路径：`%LOCALAPPDATA%\OnesWecomBot\.env`
- 任务列表：`%LOCALAPPDATA%\OnesWecomBot\tasks.json`
- 运行日志：`%LOCALAPPDATA%\OnesWecomBot\logs\run-YYYY-MM-DD.log`

> **便携模式**：如果在 `ONES企微推送助手.exe` 同级目录下放置 `.env` 文件（可参考 `.env.example`），程序会自动切换为便携模式，将 `tasks.json` 与 `logs\` 保存在 EXE 所在目录。

### 仓库结构

```text
ones-wecom-bot/
├── native/
│   ├── Program.cs       # WinForms GUI + ONES API/GraphQL 客户端 + 企微推送 + 多任务调度器
│   ├── build-exe.ps1    # 调用系统自带 .NET Framework 4.x csc.exe 的零依赖编译脚本
│   └── app.ico          # 应用程序图标
├── .env.example         # 便携模式环境变量示例
├── .gitignore           # Git 忽略规则（隔离本地 .env、日志与构建产物）
├── LICENSE              # MIT 开源许可证
└── README.md            # 项目说明文档
```

---

## 📄 开源许可

本项目基于 [MIT License](./LICENSE) 开源。
