import { HttpInterceptorFn } from '@angular/common/http'

/**
 * The host passes a per-launch token in the URL fragment (never sent to the server, never logged).
 * Kept in sessionStorage so a reload of the window keeps working; cleared from the address bar.
 */
function readToken(): string {
  const match = /token=([0-9a-f]+)/.exec(location.hash)
  if (match) {
    try {
      sessionStorage.setItem('yape.token', match[1])
    } catch {
      // storage unavailable: the in-memory value still works until reload
    }
    history.replaceState(null, '', location.pathname + location.search)
    return match[1]
  }
  try {
    return sessionStorage.getItem('yape.token') ?? ''
  } catch {
    return ''
  }
}

export const apiToken = readToken()

export const tokenInterceptor: HttpInterceptorFn = (req, next) =>
  next(req.clone({ setHeaders: { 'X-Yape-Token': apiToken } }))

/** For URLs the browser fetches itself (<img src>, WebSocket), which can't carry the header. */
export function withToken(url: string): string {
  return `${url}${url.includes('?') ? '&' : '?'}token=${apiToken}`
}
