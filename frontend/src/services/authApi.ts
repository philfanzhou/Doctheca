import { authHttpClient } from './httpClient'

export interface AdminSession {
  authenticated: true
  reason: 'authenticated'
  username: string
  expiresAt: string
}
interface AuthResponse<T> { success: boolean; data: T }
export async function getSession(): Promise<AdminSession> {
  const response = await authHttpClient.get<AuthResponse<AdminSession>>('/admin/auth/oidc/session')
  if (!response.data.success || response.data.data?.authenticated !== true) throw new Error('Session unavailable')
  return response.data.data
}
export async function getCsrf(): Promise<string> {
  // The hosted-login client answers {"token": "..."} directly (issue #70).
  const response = await authHttpClient.get<{ token: string }>('/admin/auth/oidc/csrf')
  const value = response.data?.token
  if (!value) throw new Error('Anti-forgery credential unavailable')
  return value
}
// The identity cookie belongs to the provider. Only top-level navigation can
// follow the cross-origin end-session redirect with that cookie.
export function submitLogout(token: string): void {
  const form = document.createElement('form')
  form.method = 'POST'
  form.action = '/admin/auth/oidc/logout'
  const proof = document.createElement('input')
  proof.type = 'hidden'
  proof.name = '__RequestVerificationToken'
  proof.value = token
  form.append(proof)
  document.body.append(form)
  try { form.submit() } finally { form.remove() }
}
