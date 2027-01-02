const API_BASE = (import.meta.env.VITE_API_BASE_URL as string | undefined) || "";
const TOKEN_KEY = "hyperdigit.auth.token";

export interface PermissionDefinition {
  code: string;
  label: string;
  group: string;
  description: string;
}

export interface RoleRecord {
  roleCode: string;
  roleName: string;
  description: string | null;
  permissions: string[];
  isSystem: boolean;
  userCount: number;
  updatedAt: string;
}

export interface AuthUserRecord {
  username: string;
  fullName: string;
  email: string | null;
  roleCode: string;
  roleName: string;
  permissions: string[];
  isActive: boolean;
  mustChangePassword: boolean;
  lastLoginAt: string | null;
  createdAt: string;
}

export interface LoginResponse {
  accessToken: string;
  expiresAt: string;
  user: AuthUserRecord;
}

export function getAuthToken(): string | null {
  try {
    return window.localStorage.getItem(TOKEN_KEY);
  } catch {
    return null;
  }
}

export function setAuthToken(token: string): void {
  try {
    window.localStorage.setItem(TOKEN_KEY, token);
  } catch {
    // Ignore
  }
}

export function clearAuthToken(): void {
  try {
    window.localStorage.removeItem(TOKEN_KEY);
  } catch {
    // Ignore
  }
}

export function hasPermission(user: AuthUserRecord | null, perm: string): boolean {
  if (!user) return false;
  if (user.roleCode.toUpperCase() === "ADMIN") return true;
  return user.permissions.includes(perm);
}

async function authFetch<T>(path: string, init?: RequestInit): Promise<T> {
  const token = getAuthToken();
  const res = await fetch(`${API_BASE}${path}`, {
    ...init,
    headers: {
      "Content-Type": "application/json",
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
      ...(init?.headers || {}),
    },
  });
  const text = await res.text();
  const data = text ? JSON.parse(text) : null;
  if (!res.ok) {
    throw new Error(data?.error || `HTTP ${res.status}`);
  }
  return data as T;
}

export const authApi = {
  login(username: string, password: string): Promise<LoginResponse> {
    return authFetch<LoginResponse>("/api/v1/auth/login", {
      method: "POST",
      body: JSON.stringify({ username, password }),
    });
  },
  me(): Promise<AuthUserRecord> {
    return authFetch<AuthUserRecord>("/api/v1/auth/me");
  },
  changePassword(currentPassword: string, newPassword: string): Promise<{ changed: boolean }> {
    return authFetch("/api/v1/auth/change-password", {
      method: "POST",
      body: JSON.stringify({ currentPassword, newPassword }),
    });
  },
  listPermissions(): Promise<PermissionDefinition[]> {
    return authFetch<PermissionDefinition[]>("/api/v1/admin/permissions");
  },
  listRoles(): Promise<RoleRecord[]> {
    return authFetch<RoleRecord[]>("/api/v1/admin/roles");
  },
  createRole(payload: {
    roleCode: string;
    roleName: string;
    description?: string;
    permissions: string[];
  }): Promise<RoleRecord> {
    return authFetch<RoleRecord>("/api/v1/admin/roles", {
      method: "POST",
      body: JSON.stringify(payload),
    });
  },
  updateRole(
    roleCode: string,
    payload: { roleName: string; description?: string; permissions: string[] }
  ): Promise<RoleRecord> {
    return authFetch<RoleRecord>(`/api/v1/admin/roles/${encodeURIComponent(roleCode)}`, {
      method: "PUT",
      body: JSON.stringify({ roleCode, ...payload }),
    });
  },
  deleteRole(roleCode: string): Promise<{ deleted: boolean }> {
    return authFetch(`/api/v1/admin/roles/${encodeURIComponent(roleCode)}`, {
      method: "DELETE",
    });
  },
  listUsers(): Promise<AuthUserRecord[]> {
    return authFetch<AuthUserRecord[]>("/api/v1/admin/users");
  },
  createUser(payload: {
    username: string;
    fullName: string;
    email?: string;
    password: string;
    roleCode: string;
    isActive: boolean;
  }): Promise<AuthUserRecord> {
    return authFetch<AuthUserRecord>("/api/v1/admin/users", {
      method: "POST",
      body: JSON.stringify(payload),
    });
  },
  updateUser(
    username: string,
    payload: {
      fullName: string;
      email?: string;
      roleCode: string;
      isActive: boolean;
      newPassword?: string;
    }
  ): Promise<AuthUserRecord> {
    return authFetch<AuthUserRecord>(`/api/v1/admin/users/${encodeURIComponent(username)}`, {
      method: "PUT",
      body: JSON.stringify(payload),
    });
  },
  deleteUser(username: string): Promise<{ deleted: boolean }> {
    return authFetch(`/api/v1/admin/users/${encodeURIComponent(username)}`, {
      method: "DELETE",
    });
  },
};

