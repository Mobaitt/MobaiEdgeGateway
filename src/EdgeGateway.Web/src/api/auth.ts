import request from './request'

export interface AuthenticatedUser {
  username: string
  permissions: string[]
}

export const getCurrentUser = () => request.get<AuthenticatedUser, AuthenticatedUser>('/auth/me')

export const login = (username: string, password: string) =>
  request.post<AuthenticatedUser, AuthenticatedUser>('/auth/login', { username, password })

export const logout = () => request.post('/auth/logout')
