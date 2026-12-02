'use strict';

const subtitle = document.getElementById('subtitle');
window.mediaOverlay.onSubtitle(text => {
  subtitle.textContent = typeof text === 'string' ? text : '';
  subtitle.hidden = !subtitle.textContent;
});
