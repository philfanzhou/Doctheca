<script setup lang="ts">
import { ref } from 'vue'
import { httpClient } from '../services/httpClient'
import { formatTime } from '../utils/format'

type Job = { id: string; kind: string; state: string; attempts: number; createdAt: string }
type Summary = { mode: string; counts: { state: string; count: number }[]; attention: Job[]; excluded: number }
const summary = ref<Summary>()
const busy = ref(false)
const failed = ref(false)
const url = '/admin/document-files/cleanup'
const labels: Record<string,string> = {
  pending: '待处理', retry: '等待重试', retiring: '处理或确认中', protected: '仍有引用', waiting: '观察中',
  review: '待复核', removed: '已移除', completed: '已完成', resolved: '已解决', absent: '未发现文件',
  attached: '已绑定', Automatic: '自动清理', Audit: '仅审计', Off: '已关闭',
  document: '原件', audio: '音频', run: '解析', cancel: '取消解析', legacy: '历史文件',
  'file-index': '文档索引', 'parse-index': '解析索引', upload: '上传', submission: '解析提交', unknown: '归属未知',
}
async function load(id?: string) {
  if (busy.value) return
  busy.value = true
  failed.value = false
  try {
    if (id) await httpClient.post(url + '/' + id + '/retry')
    summary.value = (await httpClient.get(url)).data.data
  } catch {
    failed.value = true
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <details class="cleanup" @toggle="($event.target as HTMLDetailsElement).open && load()">
    <summary>资源清理记录</summary>
    <div class="line">
      <span v-if="summary">定期巡检 · {{ labels[summary.mode] || summary.mode }}</span>
      <button class="btn btn-ghost btn-sm" :disabled="busy" @click="load()">刷新</button>
      <span v-if="failed" role="alert">操作失败，请刷新后重试。</span>
    </div>
    <template v-if="summary && !failed">
      <div class="line">
        <span v-for="row in summary.counts" :key="row.state">{{ labels[row.state] || row.state }} {{ row.count }}</span>
        <span v-if="!summary.counts.length">暂无记录</span>
      </div>
      <p v-if="summary.excluded">另有 {{ summary.excluded }} 条记录与当前环境不匹配，已暂停处理。</p>
      <p>巡检开关不影响已提交的删除任务。待复核文件会保留。以下最多显示 100 条记录。</p>
      <div v-for="job in summary.attention" :key="job.id" class="line record">
        <span>{{ labels[job.kind] || job.kind }} · {{ labels[job.state] || job.state }}</span>
        <code>{{ job.id }}</code>
        <span>{{ formatTime(job.createdAt) }} · 已尝试 {{ job.attempts }} 次</span>
        <button v-if="job.state !== 'review'" class="btn btn-ghost btn-sm" :disabled="busy" @click="load(job.id)">提前重试</button>
      </div>
    </template>
  </details>
</template>

<style scoped>
.cleanup { margin-bottom: 16px; padding: 14px 18px; border: 1px solid #dce1eb; border-radius: 12px; font-size: 13px; }
summary { cursor: pointer; font-weight: 600; }
.line { display: flex; flex-wrap: wrap; gap: 8px 18px; align-items: center; padding-top: 8px; }
.record { border-top: 1px solid #e5e7eb; padding-bottom: 8px; }
code { overflow-wrap: anywhere; }
</style>
