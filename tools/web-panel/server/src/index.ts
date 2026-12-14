import { createPanelApp } from './app.js';

async function main(): Promise<void> {
  const panel = createPanelApp();
  const cfg = panel.getConfig();
  const addr = await panel.listen(cfg.port, cfg.host);

  console.log('================================================================');
  console.log('  ONI Together 专用服务器 Web 控制台已启动');
  console.log(`  监听地址 : http://${addr.host}:${addr.port}`);
  console.log(`  局域网   : http://${cfg.lanAddress}:${addr.port}`);
  if (cfg.tailscaleAddress) {
    console.log(`  Tailscale: http://${cfg.tailscaleAddress}:${addr.port}`);
  }
  console.log(`  数据目录 : ${panel.dataDir}`);
  console.log(`  游戏端口 : UDP ${cfg.gamePort} / TCP ${cfg.gamePort + 1}`);
  console.log(`  桥接端口 : 127.0.0.1:${cfg.bridgePort}`);
  if (panel.generatedInitialPassword) {
    console.log('----------------------------------------------------------------');
    console.log('  [首次启动] 已生成管理员初始密码（仅显示一次）：');
    console.log(`  初始密码 : ${panel.generatedInitialPassword}`);
    console.log(`  保存位置 : ${panel.initialPasswordPath}`);
    console.log('  请登录后立即在「系统设置」中修改管理员密码！');
  }
  console.log('================================================================');

  let shuttingDown = false;
  const shutdown = async (signal: string) => {
    if (shuttingDown) return;
    shuttingDown = true;
    console.log(`[Panel] 收到 ${signal}，正在关闭控制台服务...`);
    await panel.close();
    process.exit(0);
  };

  process.on('SIGINT', () => void shutdown('SIGINT'));
  process.on('SIGTERM', () => void shutdown('SIGTERM'));
}

main().catch((err) => {
  console.error('[Panel] 启动失败:', err);
  process.exit(1);
});
