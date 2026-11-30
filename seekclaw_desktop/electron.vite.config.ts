import { resolve } from 'node:path'
import { defineConfig, externalizeDepsPlugin } from 'electron-vite'
import vue from '@vitejs/plugin-vue'
import { acpBuildFlag } from './build-defines.js'

export default defineConfig({
  main: {
    define: acpBuildFlag,
    plugins: [externalizeDepsPlugin({ include: ['electron'] })]
  },
  preload: {
    define: acpBuildFlag,
    plugins: [externalizeDepsPlugin({ include: ['electron'] })],
    build: {
      rollupOptions: {
        input: { index: resolve('src/preload/index.ts'), 'browser-window': resolve('src/preload/browser-window.ts') },
        external: ['electron'],
        output: {
          format: 'cjs',
          entryFileNames: '[name].cjs'
        }
      }
    }
  },
  renderer: {
    define: acpBuildFlag,
    resolve: {
      alias: {
        '@renderer': resolve('src/renderer/src'),
        '@shared': resolve('src/shared')
      }
    },
    plugins: [vue()]
  }
})
