import type { FileAttachment, ImageAttachment } from './types'
import { readInput, saveInput } from './local-inputs'

export interface ComposerDraft {
  value: string
  images: ImageAttachment[]
  files: FileAttachment[]
}

export const taskDrafts = new Map<string, ComposerDraft>()

export function saveTaskDraft(
  taskId: string,
  value: string,
  images: ImageAttachment[],
  files: FileAttachment[]
): void {
  if (!taskId) return
  if (value.trim() || images.length > 0 || files.length > 0) {
    const draft = {
      value,
      images: images.map(image => ({ ...image })),
      files: files.map(file => ({ ...file }))
    }
    taskDrafts.set(taskId, draft)
    void saveInput('draft', taskId, draft)
  } else {
    clearTaskDraft(taskId)
  }
}

export function getTaskDraft(taskId: string): ComposerDraft | undefined {
  if (!taskId) return undefined
  return taskDrafts.get(taskId) ?? readInput('draft', taskId)
}

export function clearTaskDraft(taskId: string): void {
  if (!taskId) return
  taskDrafts.delete(taskId)
  void saveInput('draft', taskId)
}
