# ONI Together 专用服务器 Web 控制台 (`tools/web-panel`)

面向 Windows (`192.168.0.188`) + **Node.js 24**（零原生 C++ `node-gyp` 依赖，内置 `node:sqlite`）的 ONI Together 专用服务器全站控制面板与中文工业监控界面。

## 核心特性

- **单端口 HTTP + WebSocket**（默认 `0.0.0.0:18080`）：同时托管 `/api/*`、`/ws` 与生产构建前端 `client/dist/`。
- **全站强鉴权**：除 `GET /api/auth/status`、`POST /api/auth/login` 外，所有 `/api/*` 与 `/ws` 必须携带签名 `HttpOnly; SameSite=Lax` Cookie；`crypto.scryptSync` 加盐哈希 + 登录防爆破限流。
- **多存档库 + 单活引擎监管**：每个存档拥有独立 `meta.json`、`save_files/`（含 `oni_together_checkpoints/` 与 `backups/`）、`telemetry.sqlite`（2s 原始采样 + 1m 聚合表 + 事件与结构化日志检索）与归档日志；切档自动 `/stop` 安全保存并在同一固定端口（默认 `7877` UDP / `7878` TCP）切换。
- **原版级 5 步创建新存档向导**：模式切换、星群分类（含 16/24/32 共享宇宙推荐）、种子刷新与坐标解析、每颗星球尺寸/环距/特质预览、6 项故事特质 + DLC/生态/星球混搭冲突自动清除、全部原版游戏设置 + 联机共享宇宙设置、实时创世监控。
- **单存档专属实时与历史看板 (`/saves/:id`)**：KPI 概览卡、4 组 ECharts 交互图表（15m/1h/6h/24h/7d，点击数据点直达日志时刻）、在线玩家管理、星球状态矩阵、实体普查与备份恢复、诊断日志工作台、实时控制台与一键导出 `diagnostics.zip`。

## 快速启动（188 Windows 生产环境）

```powershell
cd F:\jlw\some_code_for_use\colab\Oxygen_Not_Included_Together\tools\web-panel
.\start_panel.ps1 -DataDir "D:\oni-dedicated\panel-data" -Port 18080
```

首次启动会自动生成强随机管理员密码并打印一次，同时写入 `<DATA_DIR>\initial_password.txt`（也可通过环境变量 `PANEL_ADMIN_PASSWORD` 指定）。

## 常用脚本

```bash
npm install && npm --prefix client install
npm run typecheck   # 前后端 TypeScript 严格检查
npm run build       # 构建 server/dist 与 client/dist
npm test            # 运行完整单元与 Mock Bridge 集成测试
npm start           # 启动生产服务
```
