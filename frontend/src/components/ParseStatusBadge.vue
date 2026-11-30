<script setup lang="ts">
import { computed } from 'vue'

const props = defineProps<{ status: string | null }>()
const badge = computed(() => {
  switch (props.status) {
    case 'pending': return { color: 'blue', pulse: true, label: '等待解析' }
    case 'parsing': return { color: 'blue', pulse: true, label: '解析中' }
    case 'parsed': return { color: 'green', label: '已解析' }
    case 'failed': return { color: 'red', label: '解析失败' }
    default: return { color: 'gray', label: props.status ?? '未解析' }
  }
})
</script>

<template>
  <span class="badge" :class="badge.color"><span class="dot" :class="{ pulse: badge.pulse }"></span>{{ badge.label }}</span>
</template>
