import { defineConfig } from 'vitest/config'
import vue from '@vitejs/plugin-vue'
import { acpBuildFlag } from './build-defines.js'

export default defineConfig({
  define: acpBuildFlag,
  plugins: [vue()]
})
