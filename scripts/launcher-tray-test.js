'use strict';

const assert = require('node:assert/strict');
const { EventEmitter } = require('node:events');
const path = require('node:path');
const test = require('node:test');
const { createLauncherTray } = require('../src/launcher-tray');

function harness() {
  const iconPath = path.join(__dirname, '..', 'build', 'icon.ico');
  const calls = [];
  const trays = [];
  const state = { available: false, visible: false, failure: null };
  class Tray extends EventEmitter {
    constructor(icon) {
      super();
      if (state.failure === 'tray') throw new Error('Tray unavailable');
      assert.equal(icon, trayIcon);
      this.destroyCalls = 0;
      this.destroyed = false;
      trays.push(this);
    }
    setToolTip(value) {
      this.tip = value;
    }
    setContextMenu(value) {
      if (state.failure === 'set-menu') throw new Error('Cannot set menu');
      this.menu = value;
    }
    isDestroyed() {
      return this.destroyed;
    }
    destroy() {
      this.destroyCalls += 1;
      this.destroyed = true;
    }
  }
  const trayIcon = { isEmpty: () => state.failure === 'empty-icon' };
  const controller = createLauncherTray({
    Tray,
    Menu: { buildFromTemplate(template) {
      if (state.failure === 'build-menu') throw new Error('Cannot build menu');
      return template;
    } },
    nativeImage: { createFromPath(file) {
      calls.push('load-icon');
      assert.equal(file, iconPath);
      if (state.failure === 'load-icon') throw new Error('Cannot load icon');
      return trayIcon;
    } },
    iconPath,
    showLauncher: () => calls.push('launcher'),
    toggleFloat: () => calls.push('float'),
    quit: () => calls.push('quit'),
    getFloatState: () => state
  });
  return { controller, calls, trays, state };
}

test('托盘按需创建，反复关闭启动器时复用同一实例', () => {
  const { controller, calls, trays } = harness();
  assert.equal(controller.refresh(), false);
  assert.deepEqual(calls, []);
  assert.equal(controller.ensure(), true);
  assert.equal(controller.ensure(), true);
  assert.equal(trays.length, 1);
  assert.deepEqual(calls, ['load-icon']);
  assert.match(trays[0].tip, /显示启动器/);
});

test('图标和菜单共用显示启动器动作，退出由主进程回调处理', () => {
  const { controller, calls, trays } = harness();
  controller.ensure();
  const [tray] = trays;
  assert.equal(tray.menu[0].label, '显示启动器');
  assert.equal(tray.menu[3].label, '退出软件');
  tray.emit('click');
  tray.menu[0].click();
  tray.menu[3].click();
  assert.deepEqual(calls, ['load-icon', 'launcher', 'launcher', 'quit']);
});

test('按浮窗可用性和可见性切换菜单，刷新相同状态时保留菜单', () => {
  const { controller, calls, trays, state } = harness();
  controller.ensure();
  const [tray] = trays;
  assert.equal(tray.menu[1].label, '浮窗未启动');
  assert.equal(tray.menu[1].enabled, false);
  tray.menu[1].click();
  assert.deepEqual(calls, ['load-icon']);

  state.available = true;
  assert.equal(controller.refresh(), true);
  assert.equal(tray.menu[1].label, '显示浮窗');
  assert.equal(tray.menu[1].enabled, true);
  const showMenu = tray.menu;
  tray.menu[1].click();
  assert.deepEqual(calls, ['load-icon', 'float']);
  assert.equal(controller.refresh(), true);
  assert.equal(tray.menu, showMenu);

  state.visible = true;
  controller.refresh();
  assert.equal(tray.menu[1].label, '隐藏浮窗');
  assert.equal(tray.menu[1].enabled, true);
  state.available = false;
  showMenu[1].click();
  assert.deepEqual(calls, ['load-icon', 'float']);
  controller.refresh();
  assert.equal(tray.menu[1].label, '浮窗未启动');
});

test('图标或初始化失败时返回 false、清理已创建的实例，并允许重试', () => {
  for (const failure of ['empty-icon', 'load-icon', 'tray', 'build-menu', 'set-menu']) {
    const { controller, trays, state } = harness();
    state.failure = failure;
    assert.equal(controller.ensure(), false, failure);
    assert.equal(controller.refresh(), false);
    if (failure.endsWith('-menu')) {
      assert.equal(trays.length, 1);
      assert.equal(trays[0].destroyCalls, 1);
    } else {
      assert.equal(trays.length, 0);
    }
    state.failure = null;
    assert.equal(controller.ensure(), true, failure);
    assert.equal(trays.at(-1).isDestroyed(), false);
    assert.equal(trays.at(-1).menu[0].label, '显示启动器');
  }
});

test('刷新失败时保留恢复入口，下次刷新重试菜单', () => {
  const { controller, trays, state } = harness();
  controller.ensure();
  const [tray] = trays;
  const originalMenu = tray.menu;
  state.available = true;
  state.failure = 'set-menu';
  assert.equal(controller.refresh(), false);
  assert.equal(tray.menu, originalMenu);
  assert.equal(controller.ensure(), true);
  state.failure = null;
  assert.equal(controller.refresh(), true);
  assert.equal(tray.menu[1].label, '显示浮窗');
});

test('清理幂等，清理或托盘已销毁后可创建并初始化新实例', () => {
  const { controller, trays } = harness();
  controller.destroy();
  controller.ensure();
  controller.destroy();
  controller.destroy();
  assert.equal(trays[0].destroyCalls, 1);
  assert.equal(controller.refresh(), false);

  assert.equal(controller.ensure(), true);
  trays[1].destroy();
  assert.equal(controller.refresh(), false);
  assert.equal(controller.ensure(), true);
  assert.equal(trays[1].destroyCalls, 1);
  assert.equal(trays[2].menu[0].label, '显示启动器');
});
