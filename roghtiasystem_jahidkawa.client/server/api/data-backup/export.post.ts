export default defineEventHandler(async (event) => {
  assertAuthMutation(event)
  const response = await requestOwnedApi<ArrayBuffer>(event, '/api/data-backup/export', { method: 'POST', binary: true })
  setHeader(event, 'content-type', 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet')
  setHeader(event, 'content-disposition', response.headers.get('content-disposition') || 'attachment; filename="E-Roghtia-backup.xlsx"')
  return Buffer.from(response._data)
})
