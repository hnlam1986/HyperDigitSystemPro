import { useCallback, useEffect, useMemo, useState } from "react";
import {
  Check,
  KeyRound,
  Lock,
  Pencil,
  Plus,
  RefreshCw,
  Shield,
  Trash2,
  Unlock,
  UserPlus,
  Users,
  X,
} from "lucide-react";
import {
  authApi,
  hasPermission,
  type AuthUserRecord,
  type PermissionDefinition,
  type RoleRecord,
} from "../api/authApi";
import { FloatingToast } from "../components/FloatingToast";
import { GlassSelect } from "../components/GlassSelect";
import { SlidingPillTabs, type SlidingTabItem } from "../components/SlidingPillTabs";

interface AdminRbacModuleProps {
  currentUser: AuthUserRecord;
}

export function AdminRbacModule({ currentUser }: AdminRbacModuleProps) {
  const canManageUsers = hasPermission(currentUser, "admin.users");
  const canManageRoles = hasPermission(currentUser, "admin.roles");

  const [tab, setTab] = useState<"users" | "roles">(canManageUsers ? "users" : "roles");
  const [users, setUsers] = useState<AuthUserRecord[]>([]);
  const [roles, setRoles] = useState<RoleRecord[]>([]);
  const [permissions, setPermissions] = useState<PermissionDefinition[]>([]);
  const [loading, setLoading] = useState(false);
  const [toast, setToast] = useState<{ kind: "ok" | "err"; text: string } | null>(null);

  // Create User form
  const [newUsername, setNewUsername] = useState("");
  const [newFullName, setNewFullName] = useState("");
  const [newEmail, setNewEmail] = useState("");
  const [newPassword, setNewPassword] = useState("");
  const [newRoleCode, setNewRoleCode] = useState("INDEXER");

  // Edit User inline
  const [editingUser, setEditingUser] = useState<string | null>(null);
  const [editFullName, setEditFullName] = useState("");
  const [editEmail, setEditEmail] = useState("");
  const [editRoleCode, setEditRoleCode] = useState("INDEXER");
  const [editIsActive, setEditIsActive] = useState(true);
  const [editResetPassword, setEditResetPassword] = useState("");

  // Create / Edit Role form
  const [roleFormMode, setRoleFormMode] = useState<"create" | "edit">("create");
  const [roleCode, setRoleCode] = useState("");
  const [roleName, setRoleName] = useState("");
  const [roleDesc, setRoleDesc] = useState("");
  const [rolePerms, setRolePerms] = useState<string[]>([]);

  const showToast = useCallback((kind: "ok" | "err", text: string) => {
    setToast({ kind, text });
    window.setTimeout(() => setToast((cur) => (cur?.text === text ? null : cur)), 5000);
  }, []);

  const refreshAll = useCallback(async () => {
    setLoading(true);
    try {
      const [permsList, rolesList, usersList] = await Promise.all([
        authApi.listPermissions(),
        authApi.listRoles(),
        canManageUsers ? authApi.listUsers() : Promise.resolve([]),
      ]);
      setPermissions(permsList);
      setRoles(rolesList);
      setUsers(usersList);
    } catch (err) {
      showToast("err", err instanceof Error ? err.message : "Không tải được dữ liệu phân quyền.");
    } finally {
      setLoading(false);
    }
  }, [canManageUsers, showToast]);

  useEffect(() => {
    void refreshAll();
  }, [refreshAll]);

  const groupedPerms = useMemo(() => {
    const map = new Map<string, PermissionDefinition[]>();
    for (const p of permissions) {
      const arr = map.get(p.group) || [];
      arr.push(p);
      map.set(p.group, arr);
    }
    return Array.from(map.entries());
  }, [permissions]);

  const rbacTabs = useMemo<SlidingTabItem<"users" | "roles">[]>(() => {
    const list: SlidingTabItem<"users" | "roles">[] = [];
    if (canManageUsers) {
      list.push({
        key: "users",
        label: `Người dùng (${users.length})`,
        icon: <Users className="h-3.5 w-3.5" />,
      });
    }
    if (canManageRoles) {
      list.push({
        key: "roles",
        label: `Vai trò & Quyền (${roles.length})`,
        icon: <Shield className="h-3.5 w-3.5" />,
      });
    }
    return list;
  }, [canManageUsers, canManageRoles, users.length, roles.length]);

  const handleCreateUser = async (e: React.FormEvent) => {
    e.preventDefault();
    try {
      await authApi.createUser({
        username: newUsername.trim(),
        fullName: newFullName.trim(),
        email: newEmail.trim() || undefined,
        password: newPassword,
        roleCode: newRoleCode,
        isActive: true,
      });
      setNewUsername("");
      setNewFullName("");
      setNewEmail("");
      setNewPassword("");
      showToast("ok", `Đã tạo tài khoản '${newUsername.trim()}' thành công.`);
      await refreshAll();
    } catch (err) {
      showToast("err", err instanceof Error ? err.message : String(err));
    }
  };

  const startEditUser = (u: AuthUserRecord) => {
    setEditingUser(u.username);
    setEditFullName(u.fullName);
    setEditEmail(u.email || "");
    setEditRoleCode(u.roleCode);
    setEditIsActive(u.isActive);
    setEditResetPassword("");
  };

  const handleSaveUser = async (username: string) => {
    try {
      await authApi.updateUser(username, {
        fullName: editFullName.trim(),
        email: editEmail.trim() || undefined,
        roleCode: editRoleCode,
        isActive: editIsActive,
        newPassword: editResetPassword.trim() || undefined,
      });
      setEditingUser(null);
      showToast("ok", `Đã cập nhật tài khoản '${username}'.`);
      await refreshAll();
    } catch (err) {
      showToast("err", err instanceof Error ? err.message : String(err));
    }
  };

  const handleDeleteUser = async (username: string) => {
    if (!window.confirm(`Xóa vĩnh viễn tài khoản '${username}'?`)) return;
    try {
      await authApi.deleteUser(username);
      showToast("ok", `Đã xóa tài khoản '${username}'.`);
      await refreshAll();
    } catch (err) {
      showToast("err", err instanceof Error ? err.message : String(err));
    }
  };

  const togglePerm = (code: string) => {
    setRolePerms((prev) =>
      prev.includes(code) ? prev.filter((c) => c !== code) : [...prev, code]
    );
  };

  const startCreateRole = () => {
    setRoleFormMode("create");
    setRoleCode("");
    setRoleName("");
    setRoleDesc("");
    setRolePerms([]);
  };

  const startEditRole = (r: RoleRecord) => {
    setRoleFormMode("edit");
    setRoleCode(r.roleCode);
    setRoleName(r.roleName);
    setRoleDesc(r.description || "");
    setRolePerms([...r.permissions]);
  };

  const handleSubmitRole = async (e: React.FormEvent) => {
    e.preventDefault();
    try {
      if (roleFormMode === "create") {
        await authApi.createRole({
          roleCode: roleCode.trim().toUpperCase(),
          roleName: roleName.trim(),
          description: roleDesc.trim() || undefined,
          permissions: rolePerms,
        });
        showToast("ok", `Đã tạo vai trò '${roleCode.trim().toUpperCase()}'.`);
        startCreateRole();
      } else {
        await authApi.updateRole(roleCode, {
          roleName: roleName.trim(),
          description: roleDesc.trim() || undefined,
          permissions: rolePerms,
        });
        showToast("ok", `Đã cập nhật phân quyền cho vai trò '${roleCode}'.`);
      }
      await refreshAll();
    } catch (err) {
      showToast("err", err instanceof Error ? err.message : String(err));
    }
  };

  const handleDeleteRole = async (code: string) => {
    if (!window.confirm(`Xóa vai trò '${code}'?`)) return;
    try {
      await authApi.deleteRole(code);
      showToast("ok", `Đã xóa vai trò '${code}'.`);
      if (roleCode === code) startCreateRole();
      await refreshAll();
    } catch (err) {
      showToast("err", err instanceof Error ? err.message : String(err));
    }
  };

  return (
    <main className="mx-auto max-w-7xl space-y-5 px-4 py-5 text-xs">
      <FloatingToast toast={toast} onClose={() => setToast(null)} />

      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h2 className="text-sm font-bold text-[#13223b]">
            Quản trị Người dùng, Vai trò & Phân quyền Chức năng (RBAC)
          </h2>
          <p className="text-xs text-[#5a6f8c]">
            Tạo tài khoản, định nghĩa Role tùy chỉnh và gán quyền chi tiết theo từng phân hệ MOD-04 → MOD-08
          </p>
        </div>
        <div className="flex flex-wrap items-center gap-2.5">
          {rbacTabs.length > 0 && (
            <SlidingPillTabs
              items={rbacTabs}
              activeKey={tab}
              onChange={setTab}
              variant="pill"
            />
          )}
          <button
            type="button"
            onClick={() => void refreshAll()}
            disabled={loading}
            className="btn-glass inline-flex items-center gap-1.5 rounded-xl px-3.5 py-2 font-medium transition"
          >
            <RefreshCw className={`h-3.5 w-3.5 ${loading ? "animate-spin" : ""}`} /> Làm mới
          </button>
        </div>
      </div>

      {/* TAB 1: USERS */}
      {tab === "users" && canManageUsers && (
        <div className="space-y-4">
          <form
            autoComplete="off"
            onSubmit={(e) => void handleCreateUser(e)}
            className="glass-surface rounded-2xl p-5"
          >
            <div className="mb-3 flex items-center gap-2 text-sm font-semibold text-[#13223b]">
              <span className="flex h-7 w-7 items-center justify-center rounded-lg border border-[#b8d3fa] bg-gradient-to-br from-[#e0edff] to-[#cfe3ff] text-[#285fd1] shadow-sm">
                <UserPlus className="h-3.5 w-3.5" />
              </span>
              Tạo người dùng mới
            </div>
            <div className="grid grid-cols-1 gap-2.5 md:grid-cols-6">
              <input
                required
                name="new_rbac_username"
                autoComplete="off"
                value={newUsername}
                onChange={(e) => setNewUsername(e.target.value)}
                placeholder="Tên đăng nhập (VD: indexer02)"
                className="glass-subcard rounded-xl px-3 py-2 font-mono text-[#13223b] focus:border-[#3b72e4] focus:outline-none"
              />
              <input
                required
                name="new_rbac_fullname"
                autoComplete="off"
                value={newFullName}
                onChange={(e) => setNewFullName(e.target.value)}
                placeholder="Họ và tên"
                className="glass-subcard rounded-xl px-3 py-2 text-[#13223b] focus:border-[#3b72e4] focus:outline-none"
              />
              <input
                type="email"
                name="new_rbac_email"
                autoComplete="off"
                value={newEmail}
                onChange={(e) => setNewEmail(e.target.value)}
                placeholder="Email (tùy chọn)"
                className="glass-subcard rounded-xl px-3 py-2 text-[#13223b] focus:border-[#3b72e4] focus:outline-none"
              />
              <input
                required
                type="password"
                name="new_rbac_password"
                autoComplete="new-password"
                minLength={6}
                value={newPassword}
                onChange={(e) => setNewPassword(e.target.value)}
                placeholder="Mật khẩu (>= 6 ký tự)"
                className="glass-subcard rounded-xl px-3 py-2 text-[#13223b] focus:border-[#3b72e4] focus:outline-none"
              />
              <GlassSelect
                size="md"
                value={newRoleCode}
                onChange={setNewRoleCode}
                className="w-full"
                options={roles.map((r) => ({
                  value: r.roleCode,
                  label: `${r.roleName} (${r.roleCode})`,
                }))}
              />
              <button
                type="submit"
                className="btn-brand-active inline-flex items-center justify-center gap-1.5 rounded-xl px-3 py-2 font-semibold transition"
              >
                <Plus className="h-4 w-4" /> Tạo User
              </button>
            </div>
          </form>

          <div className="glass-surface overflow-hidden rounded-2xl">
            <table className="w-full text-left">
              <thead className="border-b border-[#d6e3f2] bg-white/60 text-[11px] text-[#5a6f8c]">
                <tr>
                  <th className="px-4 py-3">Tài khoản</th>
                  <th className="px-4 py-3">Họ tên & Email</th>
                  <th className="px-4 py-3">Vai trò</th>
                  <th className="px-4 py-3">Trạng thái</th>
                  <th className="px-4 py-3">Đăng nhập gần nhất</th>
                  <th className="px-4 py-3 text-right">Thao tác</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-[#e2ebf7]">
                {users.map((u) => {
                  const isEdit = editingUser === u.username;
                  return (
                    <tr key={u.username} className="transition hover:bg-white/65">
                      <td className="px-4 py-3 font-mono font-semibold text-[#2b5fd4]">
                        {u.username}
                      </td>
                      <td className="px-4 py-3">
                        {isEdit ? (
                          <div className="space-y-1.5">
                            <input
                              value={editFullName}
                              onChange={(e) => setEditFullName(e.target.value)}
                              className="glass-subcard w-full rounded-lg px-2.5 py-1 text-[#13223b] focus:border-[#3b72e4] focus:outline-none"
                            />
                            <input
                              value={editEmail}
                              onChange={(e) => setEditEmail(e.target.value)}
                              placeholder="Email..."
                              className="glass-subcard w-full rounded-lg px-2.5 py-1 text-[11px] text-[#2c405e] focus:border-[#3b72e4] focus:outline-none"
                            />
                            <input
                              type="password"
                              autoComplete="new-password"
                              value={editResetPassword}
                              onChange={(e) => setEditResetPassword(e.target.value)}
                              placeholder="Đặt lại mật khẩu mới (bỏ trống nếu giữ nguyên)"
                              className="glass-subcard w-full rounded-lg !border-[#f2d08c] px-2.5 py-1 text-[11px] text-[#9a5b08] focus:border-[#d17f08] focus:outline-none"
                            />
                          </div>
                        ) : (
                          <div>
                            <div className="font-semibold text-[#13223b]">{u.fullName}</div>
                            <div className="text-[11px] text-[#5a6f8c]">{u.email || "-"}</div>
                          </div>
                        )}
                      </td>
                      <td className="px-4 py-3">
                        {isEdit ? (
                          <GlassSelect
                            size="xs"
                            value={editRoleCode}
                            onChange={setEditRoleCode}
                            className="min-w-[170px] rounded-lg"
                            options={roles.map((r) => ({
                              value: r.roleCode,
                              label: `${r.roleName} (${r.roleCode})`,
                            }))}
                          />
                        ) : (
                          <span className="rounded-full border border-[#c4d5fa] bg-[#edf3ff] px-2.5 py-0.5 font-mono text-[11px] font-semibold text-[#3158c4]">
                            {u.roleName} ({u.roleCode})
                          </span>
                        )}
                      </td>
                      <td className="px-4 py-3">
                        {isEdit ? (
                          <label className="inline-flex cursor-pointer items-center gap-1.5 text-[#2c405e]">
                            <input
                              type="checkbox"
                              checked={editIsActive}
                              onChange={(e) => setEditIsActive(e.target.checked)}
                              className="accent-[#149a70]"
                            />
                            Hoạt động
                          </label>
                        ) : u.isActive ? (
                          <span className="badge-mint inline-flex items-center gap-1 rounded-full px-2.5 py-0.5 text-[11px] font-semibold">
                            <Unlock className="h-3 w-3" /> Hoạt động
                          </span>
                        ) : (
                          <span className="inline-flex items-center gap-1 rounded-full border border-[#f1b6c2] bg-gradient-to-b from-[#fef0f3] to-[#fce3e8] px-2.5 py-0.5 text-[11px] font-semibold text-[#b82848]">
                            <Lock className="h-3 w-3" /> Đã khóa
                          </span>
                        )}
                      </td>
                      <td className="px-4 py-3 font-mono text-[11px] text-[#5a6f8c]">
                        {u.lastLoginAt
                          ? new Date(u.lastLoginAt).toLocaleString("vi-VN")
                          : "Chưa đăng nhập"}
                      </td>
                      <td className="px-4 py-3 text-right">
                        {isEdit ? (
                          <div className="inline-flex gap-1.5">
                            <button
                              type="button"
                              onClick={() => void handleSaveUser(u.username)}
                              className="inline-flex items-center gap-1 rounded-lg bg-gradient-to-br from-[#149a70] to-[#1ab385] px-2.5 py-1 font-semibold text-white shadow-[0_6px_14px_-4px_rgba(20,154,112,0.45)] transition hover:brightness-105"
                            >
                              <Check className="h-3.5 w-3.5" /> Lưu
                            </button>
                            <button
                              type="button"
                              onClick={() => setEditingUser(null)}
                              className="btn-glass rounded-lg px-2 py-1 transition"
                            >
                              <X className="h-3.5 w-3.5" />
                            </button>
                          </div>
                        ) : (
                          <div className="inline-flex gap-1.5">
                            <button
                              type="button"
                              onClick={() => startEditUser(u)}
                              title="Sửa / Đổi vai trò / Đặt lại mật khẩu"
                              className="btn-glass rounded-lg p-1.5 transition"
                            >
                              <Pencil className="h-3.5 w-3.5" />
                            </button>
                            {u.username !== "admin" && (
                              <button
                                type="button"
                                onClick={() => void handleDeleteUser(u.username)}
                                title="Xóa người dùng"
                                className="rounded-lg border border-[#f1b6c2] bg-gradient-to-b from-[#fff2f4] to-[#fde4e9] p-1.5 text-[#b82848] transition hover:brightness-95"
                              >
                                <Trash2 className="h-3.5 w-3.5" />
                              </button>
                            )}
                          </div>
                        )}
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        </div>
      )}

      {/* TAB 2: ROLES & PERMISSIONS */}
      {tab === "roles" && canManageRoles && (
        <div className="grid gap-4 lg:grid-cols-12">
          <div className="space-y-2.5 lg:col-span-5">
            <div className="flex items-center justify-between px-1">
              <span className="font-semibold text-[#2c405e]">Danh sách Vai trò ({roles.length})</span>
              <button
                type="button"
                onClick={startCreateRole}
                className="btn-brand-active inline-flex items-center gap-1 rounded-xl px-3 py-1.5 text-[11px] font-semibold transition"
              >
                <Plus className="h-3.5 w-3.5" /> Tạo Role mới
              </button>
            </div>
            {roles.map((r) => (
              <div
                key={r.roleCode}
                onClick={() => startEditRole(r)}
                className={`glass-surface cursor-pointer rounded-2xl p-4 transition-all ${
                  roleFormMode === "edit" && roleCode === r.roleCode
                    ? "!border-[#5c94f5] !bg-gradient-to-br !from-[#eaf2ff]/95 !via-white/95 !to-[#f3f8ff]/95 ring-1 ring-[#356de2]/25 !shadow-[0_14px_30px_-8px_rgba(37,88,196,0.32)]"
                    : "hover:-translate-y-0.5 hover:border-[#b7d0f2]"
                }`}
              >
                <div className="flex items-center justify-between gap-2">
                  <div>
                    <div className="flex flex-wrap items-center gap-1.5">
                      <span className="font-semibold text-[#13223b]">{r.roleName}</span>
                      <span className="glass-chip rounded-md px-1.5 py-0.5 font-mono text-[10px] font-semibold text-[#2b5fd4]">
                        {r.roleCode}
                      </span>
                      {r.isSystem && (
                        <span className="rounded-full border border-[#f2d08c] bg-gradient-to-b from-[#fff8e6] to-[#fef0cf] px-2 py-0.5 text-[10px] font-semibold text-[#a56108]">
                          Hệ thống
                        </span>
                      )}
                    </div>
                    <p className="mt-1.5 text-[11px] text-[#5a6f8c]">{r.description || "-"}</p>
                  </div>
                  <div className="flex shrink-0 items-center gap-2">
                    <span className="glass-chip rounded-full px-2.5 py-0.5 text-[10px] font-semibold">
                      {r.userCount} user • {r.permissions.length} quyền
                    </span>
                    {!r.isSystem && (
                      <button
                        type="button"
                        onClick={(e) => {
                          e.stopPropagation();
                          void handleDeleteRole(r.roleCode);
                        }}
                        className="rounded-lg border border-[#f1b6c2] bg-gradient-to-b from-[#fff2f4] to-[#fde4e9] p-1.5 text-[#b82848] transition hover:brightness-95"
                        title="Xóa vai trò"
                      >
                        <Trash2 className="h-3.5 w-3.5" />
                      </button>
                    )}
                  </div>
                </div>
              </div>
            ))}
          </div>

          <form
            onSubmit={(e) => void handleSubmitRole(e)}
            className="glass-surface space-y-4 rounded-2xl p-5 lg:col-span-7"
          >
            <div className="flex items-center justify-between border-b border-[#d6e3f2] pb-3">
              <div className="flex items-center gap-2.5 text-sm font-semibold text-[#13223b]">
                <span className="flex h-7 w-7 items-center justify-center rounded-lg border border-[#c4d5fa] bg-gradient-to-br from-[#e7eeff] to-[#d6e2ff] text-[#3b57d4] shadow-sm">
                  <KeyRound className="h-3.5 w-3.5" />
                </span>
                {roleFormMode === "create"
                  ? "Tạo Vai trò & Phân quyền mới"
                  : `Chỉnh sửa phân quyền: ${roleCode}`}
              </div>
              <button
                type="submit"
                className="btn-brand-active inline-flex items-center gap-1.5 rounded-xl px-4 py-1.5 font-semibold transition"
              >
                <Check className="h-3.5 w-3.5" />
                {roleFormMode === "create" ? "Tạo Vai trò" : "Lưu Phân quyền"}
              </button>
            </div>

            <div className="grid grid-cols-2 gap-3">
              <div>
                <label className="mb-1.5 block font-medium text-[#526785]">Mã vai trò (Role Code)</label>
                <input
                  required
                  disabled={roleFormMode === "edit"}
                  value={roleCode}
                  onChange={(e) => setRoleCode(e.target.value.toUpperCase())}
                  placeholder="VD: LEAD_INDEXER"
                  className="glass-subcard w-full rounded-xl px-3 py-2 font-mono text-[#13223b] focus:border-[#3b72e4] focus:outline-none disabled:opacity-55"
                />
              </div>
              <div>
                <label className="mb-1.5 block font-medium text-[#526785]">Tên hiển thị</label>
                <input
                  required
                  value={roleName}
                  onChange={(e) => setRoleName(e.target.value)}
                  placeholder="VD: Tổ trưởng Biên mục"
                  className="glass-subcard w-full rounded-xl px-3 py-2 text-[#13223b] focus:border-[#3b72e4] focus:outline-none"
                />
              </div>
              <div className="col-span-2">
                <label className="mb-1.5 block font-medium text-[#526785]">Mô tả</label>
                <input
                  value={roleDesc}
                  onChange={(e) => setRoleDesc(e.target.value)}
                  placeholder="Mô tả phạm vi công việc của vai trò..."
                  className="glass-subcard w-full rounded-xl px-3 py-2 text-[#13223b] focus:border-[#3b72e4] focus:outline-none"
                />
              </div>
            </div>

            <div className="space-y-3">
              <div className="font-semibold text-[#13223b]">
                Ma trận quyền chức năng ({rolePerms.length}/{permissions.length})
              </div>
              <div className="grid gap-3 md:grid-cols-2">
                {groupedPerms.map(([group, items]) => (
                  <div
                    key={group}
                    className="glass-subcard rounded-xl p-3.5"
                  >
                    <div className="mb-2 text-[11px] font-bold uppercase tracking-wide text-[#2b5fd4]">
                      {group}
                    </div>
                    <div className="space-y-1.5">
                      {items.map((p) => (
                        <label
                          key={p.code}
                          className="flex cursor-pointer items-start gap-2 rounded-lg p-1.5 transition hover:bg-white/80"
                        >
                          <input
                            type="checkbox"
                            checked={rolePerms.includes(p.code)}
                            onChange={() => togglePerm(p.code)}
                            className="mt-0.5 accent-[#2b5fd4]"
                          />
                          <div>
                            <div className="font-semibold text-[#13223b]">{p.label}</div>
                            <div className="text-[10px] text-[#5a6f8c]">{p.description}</div>
                          </div>
                        </label>
                      ))}
                    </div>
                  </div>
                ))}
              </div>
            </div>
          </form>
        </div>
      )}
    </main>
  );
}

