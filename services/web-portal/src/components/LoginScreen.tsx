import { useState } from "react";
import { KeyRound, Lock, User } from "lucide-react";
import { authApi, setAuthToken, type AuthUserRecord } from "../api/authApi";
import { BrandLogo } from "./BrandLogo";

interface LoginScreenProps {
  onLoggedIn: (user: AuthUserRecord) => void;
}

export function LoginScreen({ onLoggedIn }: LoginScreenProps) {
  const [username, setUsername] = useState("admin");
  const [password, setPassword] = useState("");
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    setLoading(true);
    setError(null);
    try {
      const res = await authApi.login(username.trim(), password);
      setAuthToken(res.accessToken);
      onLoggedIn(res.user);
    } catch (err) {
      setError(err instanceof Error ? err.message : "Đăng nhập thất bại.");
    } finally {
      setLoading(false);
    }
  };

  return (
    <div className="app-canvas flex min-h-screen items-center justify-center px-4 text-[#1c2b45]">
      <div className="glass-surface w-full max-w-md rounded-2xl p-7">
        <div className="mb-6 flex items-center gap-3.5">
          <BrandLogo size="lg" />
          <div>
            <div className="flex items-center gap-2">
              <h1 className="text-base font-bold text-[#14223b]">HyperDigitSystemPro</h1>
              <span className="glass-chip rounded-full px-2.5 py-0.5 text-[10px] font-semibold text-[#4e6380]">
                TT05/2025/TT-BNV
              </span>
            </div>
            <p className="text-xs text-[#5a6f8c]">Hệ thống Số hóa Tài liệu Lưu trữ</p>
          </div>
        </div>

        {error && (
          <div className="mb-4 rounded-xl border border-rose-200 bg-rose-50 px-3.5 py-2.5 text-xs text-rose-700">
            {error}
          </div>
        )}

        <form onSubmit={(e) => void handleSubmit(e)} className="space-y-4">
          <div>
            <label className="mb-1.5 block text-xs font-semibold text-slate-700">
              Tên đăng nhập
            </label>
            <div className="relative">
              <User className="pointer-events-none absolute top-2.5 left-3 h-4 w-4 text-slate-400" />
              <input
                type="text"
                autoFocus
                required
                value={username}
                onChange={(e) => setUsername(e.target.value)}
                placeholder="admin"
                className="w-full rounded-xl border border-slate-200 bg-slate-50/70 py-2 pr-3 pl-9 text-sm text-slate-900 focus:border-blue-500 focus:bg-white focus:outline-none"
              />
            </div>
          </div>

          <div>
            <label className="mb-1.5 block text-xs font-semibold text-slate-700">Mật khẩu</label>
            <div className="relative">
              <Lock className="pointer-events-none absolute top-2.5 left-3 h-4 w-4 text-slate-400" />
              <input
                type="password"
                required
                value={password}
                onChange={(e) => setPassword(e.target.value)}
                placeholder="••••••••"
                className="w-full rounded-xl border border-slate-200 bg-slate-50/70 py-2 pr-3 pl-9 text-sm text-slate-900 focus:border-blue-500 focus:bg-white focus:outline-none"
              />
            </div>
          </div>

          <button
            type="submit"
            disabled={loading}
            className="btn-brand-active inline-flex w-full items-center justify-center gap-2 rounded-xl px-4 py-2.5 text-sm font-semibold transition disabled:opacity-50"
          >
            <KeyRound className="h-4 w-4" />
            {loading ? "Đang xác thực..." : "Đăng nhập hệ thống"}
          </button>
        </form>

        <div className="mt-5 rounded-xl border border-slate-200 bg-slate-50 p-3 text-[11px] text-slate-500">
          Tài khoản khởi tạo mặc định: <code className="font-semibold text-blue-700">admin</code> /{" "}
          <code className="font-semibold text-blue-700">Admin@123456</code>
        </div>
      </div>
    </div>
  );
}
