<script setup lang="ts">
import { appOverlayAttribute, type AppOverlayKind } from '../app-overlay'

withDefaults(defineProps<{
  kind: AppOverlayKind
  as?: 'div' | 'section' | 'button'
}>(), { as: 'div' })
</script>

<template>
  <component :is="as" :[appOverlayAttribute]="kind">
    <slot />
  </component>
</template>
