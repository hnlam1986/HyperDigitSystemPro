import { useEffect, useRef, useState } from "react";
import { Calendar, ChevronLeft, ChevronRight } from "lucide-react";
import { GlassSelect } from "./GlassSelect";

interface DateMaskedInputProps {
  value: string;
  onChange: (nextVal: string) => void;
  onFocus?: (e: React.FocusEvent<HTMLInputElement>) => void;
  placeholder?: string;
  readOnly?: boolean;
  className?: string;
}

const WEEKDAYS = ["T2", "T3", "T4", "T5", "T6", "T7", "CN"];

/** Format up to 8 digits as dd/MM/yyyy (e.g. "23102025" -> "23/10/2025"). */
export function formatDateMask(raw: string): string {
  const digits = raw.replace(/\D/g, "").slice(0, 8);
  if (digits.length <= 2) return digits;
  if (digits.length <= 4) return `${digits.slice(0, 2)}/${digits.slice(2)}`;
  return `${digits.slice(0, 2)}/${digits.slice(2, 4)}/${digits.slice(4)}`;
}

function parseDdMmYyyy(val: string): { day: number; month: number; year: number } | null {
  const m = /^(\d{2})\/(\d{2})\/(\d{4})$/.exec(val.trim());
  if (!m) return null;
  const day = Number(m[1]);
  const month = Number(m[2]);
  const year = Number(m[3]);
  if (day < 1 || day > 31 || month < 1 || month > 12 || year < 1900 || year > 2100) return null;
  return { day, month, year };
}

function pad2(n: number): string {
  return String(n).padStart(2, "0");
}

export function DateMaskedInput({
  value,
  onChange,
  onFocus,
  placeholder = "dd/MM/yyyy",
  readOnly = false,
  className = "",
}: DateMaskedInputProps) {
  const wrapperRef = useRef<HTMLDivElement | null>(null);
  const [open, setOpen] = useState(false);

  const parsed = parseDdMmYyyy(value);
  const now = new Date();
  const [viewYear, setViewYear] = useState<number>(parsed?.year ?? now.getFullYear());
  const [viewMonth, setViewMonth] = useState<number>(parsed?.month ?? now.getMonth() + 1); // 1..12

  useEffect(() => {
    if (!open) return;
    const onDocMouseDown = (e: MouseEvent) => {
      const target = e.target as HTMLElement | null;
      if (target?.closest('[data-glass-select-portal="true"]')) {
        return;
      }
      if (wrapperRef.current && target && !wrapperRef.current.contains(target)) {
        setOpen(false);
      }
    };
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === "Escape") setOpen(false);
    };
    document.addEventListener("mousedown", onDocMouseDown);
    window.addEventListener("keydown", onKeyDown);
    return () => {
      document.removeEventListener("mousedown", onDocMouseDown);
      window.removeEventListener("keydown", onKeyDown);
    };
  }, [open]);

  const toggleOpen = () => {
    if (readOnly) return;
    if (!open) {
      const p = parseDdMmYyyy(value);
      const today = new Date();
      setViewYear(p?.year ?? today.getFullYear());
      setViewMonth(p?.month ?? today.getMonth() + 1);
    }
    setOpen((v) => !v);
  };

  const prevMonth = () => {
    if (viewMonth === 1) {
      setViewMonth(12);
      setViewYear((y) => y - 1);
    } else {
      setViewMonth((m) => m - 1);
    }
  };

  const nextMonth = () => {
    if (viewMonth === 12) {
      setViewMonth(1);
      setViewYear((y) => y + 1);
    } else {
      setViewMonth((m) => m + 1);
    }
  };

  // Build 42-cell calendar grid starting on Monday (T2)
  const firstOfMonth = new Date(viewYear, viewMonth - 1, 1);
  const startDow = (firstOfMonth.getDay() + 6) % 7; // 0 = Monday .. 6 = Sunday
  const daysInMonth = new Date(viewYear, viewMonth, 0).getDate();
  const daysInPrevMonth = new Date(viewYear, viewMonth - 1, 0).getDate();

  const cells: Array<{ day: number; month: number; year: number; inMonth: boolean }> = [];
  for (let i = startDow - 1; i >= 0; i--) {
    const pm = viewMonth === 1 ? 12 : viewMonth - 1;
    const py = viewMonth === 1 ? viewYear - 1 : viewYear;
    cells.push({ day: daysInPrevMonth - i, month: pm, year: py, inMonth: false });
  }
  for (let d = 1; d <= daysInMonth; d++) {
    cells.push({ day: d, month: viewMonth, year: viewYear, inMonth: true });
  }
  const rem = 42 - cells.length;
  for (let d = 1; d <= rem; d++) {
    const nm = viewMonth === 12 ? 1 : viewMonth + 1;
    const ny = viewMonth === 12 ? viewYear + 1 : viewYear;
    cells.push({ day: d, month: nm, year: ny, inMonth: false });
  }

  const pickDate = (day: number, month: number, year: number) => {
    onChange(`${pad2(day)}/${pad2(month)}/${year}`);
    setOpen(false);
  };

  const pickToday = () => {
    const t = new Date();
    pickDate(t.getDate(), t.getMonth() + 1, t.getFullYear());
  };

  return (
    <div ref={wrapperRef} className="relative flex items-center">
      <input
        type="text"
        inputMode="numeric"
        maxLength={10}
        readOnly={readOnly}
        tabIndex={readOnly ? -1 : undefined}
        placeholder={placeholder}
        value={value}
        onFocus={onFocus}
        onChange={(e) => {
          if (readOnly) return;
          onChange(formatDateMask(e.target.value));
        }}
        className={`${className} pr-8`}
      />

      {!readOnly && (
        <button
          type="button"
          tabIndex={-1}
          onClick={toggleOpen}
          title="Chọn ngày từ lịch"
          className="absolute right-1.5 rounded-lg p-1 text-[#526785] transition hover:bg-[#edf5ff] hover:text-[#2b5fd4]"
        >
          <Calendar className="h-3.5 w-3.5" />
        </button>
      )}

      {open && !readOnly && (
        <div className="absolute top-full right-0 z-50 mt-1.5 w-68 rounded-2xl border border-[#c8dcf5] bg-white/95 p-3 text-xs text-[#13223b] backdrop-blur-xl shadow-[0_22px_48px_-12px_rgba(24,52,102,0.28),0_8px_18px_-4px_rgba(24,52,102,0.12),inset_0_1px_0_rgba(255,255,255,0.98)]">
          {/* Header: Month / Year + Nav */}
          <div className="mb-2 flex items-center justify-between gap-1">
            <button
              type="button"
              onClick={prevMonth}
              className="btn-glass rounded-lg p-1 transition"
              title="Tháng trước"
            >
              <ChevronLeft className="h-3.5 w-3.5" />
            </button>

            <div className="flex items-center gap-1 font-semibold">
              <GlassSelect
                size="xs"
                value={String(viewMonth)}
                onChange={(v) => setViewMonth(Number(v))}
                className="min-w-[92px] rounded-lg font-semibold"
                options={Array.from({ length: 12 }, (_, i) => ({
                  value: String(i + 1),
                  label: `Tháng ${i + 1}`,
                }))}
              />
              <input
                type="number"
                value={viewYear}
                min={1900}
                max={2100}
                onChange={(e) => {
                  const y = Number(e.target.value);
                  if (y >= 1900 && y <= 2100) setViewYear(y);
                }}
                className="glass-subcard w-16 rounded-lg px-1.5 py-0.5 text-center font-mono text-xs text-[#13223b] focus:border-[#3b72e4] focus:outline-none"
              />
            </div>

            <button
              type="button"
              onClick={nextMonth}
              className="btn-glass rounded-lg p-1 transition"
              title="Tháng sau"
            >
              <ChevronRight className="h-3.5 w-3.5" />
            </button>
          </div>

          {/* Weekday headings */}
          <div className="mb-1 grid grid-cols-7 text-center text-[10px] font-semibold text-[#6f84a1]">
            {WEEKDAYS.map((w) => (
              <div key={w} className="py-1">
                {w}
              </div>
            ))}
          </div>

          {/* Days grid */}
          <div className="grid grid-cols-7 gap-0.5 text-center">
            {cells.map((c, idx) => {
              const isSelected =
                parsed &&
                parsed.day === c.day &&
                parsed.month === c.month &&
                parsed.year === c.year;
              const isToday =
                now.getDate() === c.day &&
                now.getMonth() + 1 === c.month &&
                now.getFullYear() === c.year;

              return (
                <button
                  key={idx}
                  type="button"
                  onClick={() => pickDate(c.day, c.month, c.year)}
                  className={`rounded-xl py-1.5 text-[11px] transition ${
                    isSelected
                      ? "bg-gradient-to-r from-[#d8eaff] to-[#e6f2ff] font-bold text-[#1d4fb8] shadow-[inset_0_0_0_1px_rgba(130,178,248,0.65)]"
                      : isToday
                        ? "border border-[#b6d2fa] bg-[#eef5ff] font-semibold text-[#1d4fb8]"
                        : c.inMonth
                          ? "font-medium text-[#243754] hover:bg-[#edf5ff] hover:text-[#1e4aa8]"
                          : "text-[#b6c4d8] hover:bg-[#f5f9ff]"
                  }`}
                >
                  {c.day}
                </button>
              );
            })}
          </div>

          {/* Footer actions */}
          <div className="mt-2 flex items-center justify-between border-t border-[#e2ebf7] pt-2">
            <button
              type="button"
              onClick={() => {
                onChange("");
                setOpen(false);
              }}
              className="rounded-lg px-2.5 py-1 text-[11px] font-medium text-[#5a6f8c] transition hover:bg-[#fef0f3] hover:text-[#b82848]"
            >
              Xóa
            </button>
            <button
              type="button"
              onClick={pickToday}
              className="rounded-lg px-2.5 py-1 text-[11px] font-semibold text-[#2b5fd4] transition hover:bg-[#edf5ff]"
            >
              Hôm nay
            </button>
          </div>
        </div>
      )}
    </div>
  );
}
