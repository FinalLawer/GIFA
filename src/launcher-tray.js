'use strict';

function createLauncherTray({ Tray, Menu, nativeImage, iconPath, showLauncher, toggleFloat, quit, getFloatState }) {
  let tray = null;
  let floatLabel = null;

  function updateMenu() {
    const { available, visible } = getFloatState();
    const label = !available ? '浮窗未启动' : visible ? '隐藏浮窗' : '显示浮窗';
    if (floatLabel === label) return;
    const menu = Menu.buildFromTemplate([
      { label: '显示启动器', click: showLauncher },
      {
        label,
        enabled: available,
        click: () => {
          if (getFloatState().available) toggleFloat();
        }
      },
      { type: 'separator' },
      { label: '退出软件', click: quit }
    ]);
    tray.setContextMenu(menu);
    floatLabel = label;
  }

  function refresh() {
    if (!tray) return false;
    try {
      if (tray.isDestroyed()) return false;
      updateMenu();
      return true;
    } catch (err) {
      console.warn('[tray] 更新菜单失败：', err.message);
      return false;
    }
  }

  // 启动器只有在图标和恢复入口均就绪后才可以隐藏。
  function ensure() {
    try {
      if (tray && !tray.isDestroyed()) return true;
      const icon = nativeImage.createFromPath(iconPath);
      if (icon.isEmpty()) throw new Error('托盘图标为空');
      tray = new Tray(icon);
      floatLabel = null;
      tray.setToolTip('原神跟跑助手 · 单击显示启动器');
      updateMenu();
      tray.on('click', showLauncher);
      return true;
    } catch (err) {
      console.warn('[tray] 创建托盘失败：', err.message);
      destroy();
      return false;
    }
  }

  function destroy() {
    const current = tray;
    tray = null;
    floatLabel = null;
    if (!current) return;
    try {
      if (!current.isDestroyed()) current.destroy();
    } catch (err) {
      console.warn('[tray] 销毁托盘失败：', err.message);
    }
  }

  return { ensure, refresh, destroy };
}

module.exports = { createLauncherTray };
