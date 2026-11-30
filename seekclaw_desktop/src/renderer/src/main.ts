import { installWebPolyfills } from './web-polyfills'

import { createApp } from 'vue'
import './styles/typography.css'
import './styles.css'
import './styles/foundation.css'
import './styles/shell.css'
import './styles/chat.css'
import './styles/workspaces.css'
if (window.seekclawBrowserWindow) {
  void import('./BrowserWindowRoot.vue').then(({ default: root }) => createApp(root).mount('#app'))
} else {
  installWebPolyfills()
  void import('./WebRoot.vue').then(({ default: root }) => createApp(root).mount('#app'))
}
