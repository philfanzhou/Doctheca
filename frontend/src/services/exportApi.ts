import { httpClient } from './httpClient'
import { isAxiosError } from 'axios'

function readingUrl(path: string, clean: boolean): string {
  return clean ? path + '?mode=clean' : path
}

async function readResult(path: string, clean: boolean, blob = true) {
  try {
    const response = await httpClient.get(readingUrl(path, clean), {
      responseType: blob ? 'blob' : 'json',
    })
    if (clean && response.headers['x-doctheca-mode'] !== 'clean') {
      throw new Error('阅读版暂不可用，请切换至原文')
    }
    return response
  } catch (error) {
    if (clean && isAxiosError(error) && error.response?.status === 409) {
      throw new Error('已有人工校订，请在结构标注中查看校订内容')
    }
    throw error
  }
}

export async function previewCleanMarkdown(parseId: string): Promise<string> {
  const response = await readResult(`/admin/document-parses/${parseId}/markdown`, true, false)
  return response.data.markdownContent
}

function extractFileName(response: { headers: Record<string, unknown> }, fallback: string): string {
  const disposition = response.headers['content-disposition'] as string | undefined
  if (disposition) {
    const match = disposition.match(/filename[^;=\n]*=(([']).*?\2|[^;\n]*)/)
    if (match && match[1]) {
      return match[1].replace(/['"]/g, '')
    }
  }
  return fallback
}

export async function exportMarkdown(id: string, clean = false): Promise<{ blob: Blob; fileName: string }> {
  const response = await readResult(`/admin/document-files/${id}/export/markdown`, clean)
  const fileName = extractFileName(response, 'document_markdown.zip')
  return { blob: response.data as Blob, fileName }
}

export async function exportHtml(id: string, clean = false): Promise<{ blob: Blob; fileName: string }> {
  const response = await readResult(`/admin/document-files/${id}/export/html`, clean)
  const fileName = extractFileName(response, 'document.html')
  return { blob: response.data as Blob, fileName }
}

export async function exportParseMarkdown(parseId: string, clean = false): Promise<{ blob: Blob; fileName: string }> {
  const response = await readResult(`/admin/document-parses/${parseId}/export/markdown`, clean)
  const fileName = extractFileName(response, 'document_markdown.zip')
  return { blob: response.data as Blob, fileName }
}

export async function exportParseHtml(parseId: string, clean = false): Promise<{ blob: Blob; fileName: string }> {
  const response = await readResult(`/admin/document-parses/${parseId}/export/html`, clean)
  const fileName = extractFileName(response, 'document.html')
  return { blob: response.data as Blob, fileName }
}
