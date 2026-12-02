'use strict';

const { contextBridge, ipcRenderer } = require('electron');

contextBridge.exposeInMainWorld('mediaOverlay', {
  onDanmaku: (callback) => { ipcRenderer.on('media-overlay:danmaku', (_event, state) => callback(state)); },
  onSubtitle: (callback) => { ipcRenderer.on('media-overlay:subtitle', (_event, text) => callback(text)); }
});
