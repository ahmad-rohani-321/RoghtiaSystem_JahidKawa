import { getHeader } from 'h3'

export default defineEventHandler(async (event) => {
  assertAuthMutation(event)
  const contentType = getHeader(event, 'content-type') || ''
  if (!contentType.toLowerCase().startsWith('multipart/form-data;')) throw createError({ statusCode: 415, data: { code: 'INVALID_BACKUP' } })
  const body = await readLimitedBody(event, 20 * 1024 * 1024, 'INVALID_BACKUP')
  return (await requestOwnedApi(event, '/api/data-backup/restore', { method: 'POST', body, contentType }))._data
})