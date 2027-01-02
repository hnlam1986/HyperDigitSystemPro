import { AlertTriangle, CheckCircle2, Info, X } from "lucide-react";

export interface ToastMessage {
  kind: "info" | "ok" | "err";
  text: string;
}

interface FloatingToastProps {
  toast: ToastMessage | null;
  onClose?: () => void;
}

export function FloatingToast({ toast, onClose }: FloatingToastProps) {
  if (!toast) return null;

  const styles =
    toast.kind === "err"
      ? "border-rose-300 bg-white text-rose-800 shadow-[0_12px_32px_-6px_rgba(225,29,72,0.22)]"
      : toast.kind === "ok"
        ? "border-emerald-300 bg-white text-emerald-800 shadow-[0_12px_32px_-6px_rgba(5,150,105,0.2)]"
        : "border-blue-300 bg-white text-blue-800 shadow-[0_12px_32px_-6px_rgba(37,99,235,0.2)]";

  const icon =
    toast.kind === "err" ? (
      <AlertTriangle className="mt-0.5 h-4 w-4 shrink-0 text-rose-500" />
    ) : toast.kind === "ok" ? (
      <CheckCircle2 className="mt-0.5 h-4 w-4 shrink-0 text-emerald-500" />
    ) : (
      <Info className="mt-0.5 h-4 w-4 shrink-0 text-blue-500" />
    );

  return (
    <div
      role="status"
      aria-live="polite"
      className={`pointer-events-auto fixed right-5 bottom-5 z-50 flex max-w-md items-start gap-2.5 rounded-xl border px-4 py-3 text-xs font-medium backdrop-blur-md transition-all ${styles}`}
    >
      {icon}
      <span className="leading-relaxed">{toast.text}</span>
      {onClose && (
        <button
          type="button"
          onClick={onClose}
          className="ml-1 rounded p-0.5 text-slate-400 hover:bg-slate-100 hover:text-slate-700"
          title="Đóng thông báo"
        >
          <X className="h-3.5 w-3.5" />
        </button>
      )}
    </div>
  );
}

