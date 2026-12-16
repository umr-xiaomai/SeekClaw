import type { ComposerDraft } from './composer-drafts'
import type { QueuedMessage, ThreadItem } from './types'

export interface PendingSubmission {
  clientTurnId: string
  message?: QueuedMessage
}

interface InputKinds {
  draft: ComposerDraft
  queue: QueuedMessage[]
  pending: PendingSubmission
}

const storeName = 'inputs'
const saved = new Map<string, InputKinds[keyof InputKinds]>()
let database: IDBDatabase | undefined

export function inputKey(thread: Pick<ThreadItem, 'projectId' | 'sessionId' | 'sshConnectionId'>): string {
  const owner = thread.projectId ?? 'global'
  return thread.sessionId ? `${owner}:session:${thread.sessionId}` : `${owner}:new:${thread.sshConnectionId ?? ''}`
}

// IndexedDB can hold image attachments without blocking the input event on base64 JSON.
// In a private browser or without disk space, keep using the in-memory copy.
export async function openLocalInputs(): Promise<void> {
  if (database || typeof indexedDB === 'undefined') return
  try {
    database = await new Promise<IDBDatabase>((resolve, reject) => {
      const request = indexedDB.open('seekclaw-local-inputs', 1)
      request.onupgradeneeded = () => request.result.createObjectStore(storeName, { keyPath: 'key' })
      request.onsuccess = () => resolve(request.result)
      request.onerror = () => reject(request.error)
    })
    const db = database
    db.onversionchange = () => { db.close(); database = undefined }
    const store = db.transaction(storeName).objectStore(storeName)
    await new Promise<void>((resolve, reject) => {
      const request = store.openCursor()
      request.onerror = () => reject(request.error)
      request.onsuccess = () => {
        const cursor = request.result
        if (!cursor) return resolve()
        const { key, value } = cursor.value
        if (!saved.has(key)) saved.set(key, value)
        cursor.continue()
      }
    })
  } catch { /* The current window can always retain unsent inputs. */ }
}

export function readInput<K extends keyof InputKinds>(kind: K, owner: string): InputKinds[K] | undefined {
  return saved.get(`${kind}:${owner}`) as InputKinds[K] | undefined
}

export function saveInput<K extends keyof InputKinds>(
  kind: K, owner: string, value?: InputKinds[K], requirePersistence = false
): Promise<void> {
  const key = `${kind}:${owner}`
  if (value) saved.set(key, value)
  else saved.delete(key)
  const db = database
  if (!db) return requirePersistence ? Promise.reject(new Error('Local input storage unavailable')) : Promise.resolve()
  return new Promise<void>((resolve, reject) => {
    try {
      const transaction = db.transaction(storeName, 'readwrite')
      transaction.oncomplete = () => resolve()
      transaction.onabort = () => requirePersistence ? reject(transaction.error) : resolve()
      const store = transaction.objectStore(storeName)
      if (value) store.put({ key, value })
      else store.delete(key)
    } catch (error) {
      if (requirePersistence) reject(error)
      else resolve()
    }
  })
}

export function copyQueuedMessage(item: QueuedMessage): QueuedMessage {
  return {
    ...item, ...(item.pendingSteer && { pendingSteer: { ...item.pendingSteer, scope: { ...item.pendingSteer.scope } } }),
    images: item.images.map(image => ({ ...image })), files: item.files?.map(file => ({ ...file }))
  }
}

export function saveQueue(thread: ThreadItem): void {
  const items = thread.queuedMessages
  void saveInput('queue', inputKey(thread), items?.length ? items.map(copyQueuedMessage) : undefined)
}

export function forgetInputs(owner: string): void {
  void saveInput('draft', owner)
  void saveInput('queue', owner)
  void saveInput('pending', owner)
}

export function clearLocalInputs(): void {
  saved.clear()
  database?.transaction(storeName, 'readwrite').objectStore(storeName).clear()
}
