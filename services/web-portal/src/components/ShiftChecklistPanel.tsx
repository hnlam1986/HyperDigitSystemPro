import { useState } from "react";
import { CheckSquare, ClipboardCheck } from "lucide-react";
import { GlassSelect } from "./GlassSelect";

interface ShiftRecord {
  id: string;
  shift: "Sáng (06:00-14:00)" | "Chiều (14:00-22:00)" | "Tối (22:00-06:00)";
  operator: string;
  signedAt: string;
  checkedCount: number;
  totalCount: number;
  note: string;
}

const CHECKLIST_ITEMS = [
  "Kiểm tra cụm OCR Worker (MOD-02) trạng thái ONLINE, veraPDF = True, ONNX models đã nạp đủ",
  "Kiểm tra hàng đợi RabbitMQ (/hyperbpo): DLQ = 0 hoặc đã phân loại xử lý Retry DLQ",
  "Kiểm tra dung lượng trống RustFS S3 (raw-scan / pdfa-clean) và NVMe đệm (/var/tmp/ocr-nvme > 20%)",
  "Xác nhận bản sao lưu PostgreSQL (pg_dump -Fc + SHA-256) hoàn tất trong vòng ≤ 24 giờ",
  "Kiểm tra an toàn thông tin: mạng LAN offline 100%, khóa cổng USB & tem niêm phong trạm ký số",
];

const STORAGE_KEY = "hyperdigit_mod08_shift_checklists_v1";

function loadHistory(): ShiftRecord[] {
  try {
    const raw = localStorage.getItem(STORAGE_KEY);
    return raw ? (JSON.parse(raw) as ShiftRecord[]) : [];
  } catch {
    return [];
  }
}

export function ShiftChecklistPanel() {
  const [shift, setShift] = useState<ShiftRecord["shift"]>("Sáng (06:00-14:00)");
  const [operator, setOperator] = useState("ops-admin");
  const [note, setNote] = useState("");
  const [checked, setChecked] = useState<boolean[]>(
    () => CHECKLIST_ITEMS.map(() => false)
  );
  const [history, setHistory] = useState<ShiftRecord[]>(loadHistory);

  const allChecked = checked.every(Boolean);

  const handleToggle = (idx: number) => {
    setChecked((prev) => prev.map((v, i) => (i === idx ? !v : v)));
  };

  const handleSign = (e: React.FormEvent) => {
    e.preventDefault();
    const record: ShiftRecord = {
      id: `SHIFT-${Date.now()}`,
      shift,
      operator: operator.trim() || "ops-admin",
      signedAt: new Date().toLocaleString("vi-VN"),
      checkedCount: checked.filter(Boolean).length,
      totalCount: CHECKLIST_ITEMS.length,
      note: note.trim(),
    };
    const next = [record, ...history].slice(0, 20);
    setHistory(next);
    localStorage.setItem(STORAGE_KEY, JSON.stringify(next));
    setNote("");
    setChecked(CHECKLIST_ITEMS.map(() => false));
  };

  return (
    <div className="grid gap-4 lg:grid-cols-5">
      <form
        onSubmit={handleSign}
        className="glass-surface space-y-4 rounded-2xl p-5 lg:col-span-3"
      >
        <div className="flex items-center justify-between">
          <h3 className="flex items-center gap-2 text-sm font-bold text-slate-800">
            <ClipboardCheck className="h-4 w-4 text-emerald-600" />
            Checklist Giám sát 3 Ca (UC-08.4)
          </h3>
          <GlassSelect
            value={shift}
            onChange={(v) => setShift(v as ShiftRecord["shift"])}
            className="min-w-[185px] font-medium"
            options={[
              { value: "Sáng (06:00-14:00)", label: "Ca Sáng (06:00-14:00)" },
              { value: "Chiều (14:00-22:00)", label: "Ca Chiều (14:00-22:00)" },
              { value: "Tối (22:00-06:00)", label: "Ca Tối (22:00-06:00)" },
            ]}
          />
        </div>

        <div className="space-y-2">
          {CHECKLIST_ITEMS.map((label, idx) => (
            <label
              key={idx}
              className="flex cursor-pointer items-start gap-2.5 rounded-xl border border-slate-200/80 bg-slate-50/70 p-3 text-xs text-slate-700 hover:border-blue-300"
            >
              <input
                type="checkbox"
                checked={checked[idx]}
                onChange={() => handleToggle(idx)}
                className="mt-0.5 h-4 w-4 accent-emerald-600"
              />
              <span>{label}</span>
            </label>
          ))}
        </div>

        <div className="grid gap-3 sm:grid-cols-2">
          <div>
            <label className="block text-xs font-medium text-slate-500">Người trực ca</label>
            <input
              type="text"
              value={operator}
              onChange={(e) => setOperator(e.target.value)}
              className="mt-1 w-full rounded-xl border border-slate-200 bg-slate-50 px-3 py-1.5 text-sm text-slate-800"
            />
          </div>
          <div>
            <label className="block text-xs font-medium text-slate-500">Ghi chú bàn giao ca</label>
            <input
              type="text"
              value={note}
              onChange={(e) => setNote(e.target.value)}
              placeholder="Không có sự cố / ghi chú xử lý DLQ..."
              className="mt-1 w-full rounded-xl border border-slate-200 bg-slate-50 px-3 py-1.5 text-sm text-slate-800"
            />
          </div>
        </div>

        <div className="flex justify-end">
          <button
            type="submit"
            disabled={!allChecked}
            className="inline-flex items-center gap-2 rounded-xl bg-emerald-600 px-4 py-2 text-xs font-semibold text-white shadow-sm hover:bg-emerald-700 disabled:cursor-not-allowed disabled:opacity-45"
          >
            <CheckSquare className="h-4 w-4" />
            Ký xác nhận hoàn tất Checklist ca
          </button>
        </div>
      </form>

      <div className="glass-surface rounded-2xl p-5 lg:col-span-2">
        <h3 className="mb-3 text-sm font-bold text-slate-800">
          Nhật ký xác nhận ca gần nhất
        </h3>
        {history.length === 0 ? (
          <p className="text-xs text-slate-500">
            Chưa có biên bản xác nhận ca nào được lưu trên trình duyệt này.
          </p>
        ) : (
          <div className="space-y-2.5">
            {history.map((item) => (
              <div
                key={item.id}
                className="rounded-xl border border-slate-200/80 bg-slate-50/70 p-3 text-xs"
              >
                <div className="flex items-center justify-between font-semibold text-emerald-700">
                  <span>{item.shift}</span>
                  <span className="font-mono text-[11px] text-slate-400">
                    {item.signedAt}
                  </span>
                </div>
                <div className="mt-1 text-slate-700">
                  Trực ca: <strong>{item.operator}</strong> • Đạt{" "}
                  {item.checkedCount}/{item.totalCount} hạng mục
                </div>
                {item.note && (
                  <div className="mt-1 text-slate-500">Ghi chú: {item.note}</div>
                )}
              </div>
            ))}
          </div>
        )}
      </div>
    </div>
  );
}

