import type { components } from '@/api/schema'

export type DeviceDto = components['schemas']['DeviceDto']
export type RemoteSessionDto = components['schemas']['RemoteSessionDto']
export type RemoteSessionMode = components['schemas']['RemoteSessionMode']
export type RemoteSecureDesktopLevel = NonNullable<components['schemas']['RemoteSecureDesktopLevel']>
export type AgentSetupDto = components['schemas']['AgentSetupDto']

export interface DeviceChangedEvent { deviceId: string }

/** 接口错误：带服务器的说明（ProblemDetails.detail / title） */
export class RemoteApiError extends Error {
  readonly status: number
  constructor(status: number, message: string) {
    super(message)
    this.status = status
  }
}

type Result<T> = { data?: T; error?: unknown; response: Response }

export async function unwrap<T>(request: Promise<Result<T>>): Promise<T> {
  let r: Result<T>
  try {
    r = await request
  } catch {
    throw new RemoteApiError(0, '网络不通')
  }
  if (!r.response.ok) {
    const problem = r.error as { title?: string; detail?: string | null } | undefined
    throw new RemoteApiError(r.response.status, problem?.detail || problem?.title || `HTTP ${r.response.status}`)
  }
  return r.data as T
}
