/**
 * 管理员的通话诊断（GET /api/telemetry/calls）：最近几通通话、每台设备的遥测和响铃推送结果。
 * 网页不展示，只原样复制出去给人或工具分析；所以不走生成的类型，拿到什么就复制什么。
 */

export const CALL_DIAGNOSTICS_LIMIT = 20

/** 取诊断数据，整理成缩进好的 JSON 文本；count 是里面有几通通话。失败抛错（由调用方提示）。 */
export async function fetchCallDiagnostics(limit = CALL_DIAGNOSTICS_LIMIT): Promise<{ text: string; count: number }> {
  const response = await fetch(`/api/telemetry/calls?${new URLSearchParams({ limit: String(limit) })}`, {
    credentials: 'include',
    // 本站 API 从不重定向；被 Access 拦下时不跟着跳到登录页，当失败处理
    redirect: 'manual',
    headers: { Accept: 'application/json' },
  })
  if (!response.ok) throw new Error(`HTTP ${response.status}`)
  const data = (await response.json()) as { calls?: unknown[] }
  return { text: JSON.stringify(data, null, 2), count: data.calls?.length ?? 0 }
}

/** 取诊断数据并放进剪贴板，返回通话数。 */
export async function copyCallDiagnostics(limit = CALL_DIAGNOSTICS_LIMIT): Promise<number> {
  const { text, count } = await fetchCallDiagnostics(limit)
  if (!navigator.clipboard?.writeText) throw new Error('clipboard unavailable')
  await navigator.clipboard.writeText(text)
  return count
}
