import { installWebPolyfills } from './web-polyfills'

installWebPolyfills()

import { createApp } from 'vue'
import './styles/typography.css'
import './styles.css'
import './styles/foundation.css'
import './styles/shell.css'
import './styles/chat.css'
import './styles/workspaces.css'
import WebRoot from './WebRoot.vue'

createApp(WebRoot).mount('#app')
