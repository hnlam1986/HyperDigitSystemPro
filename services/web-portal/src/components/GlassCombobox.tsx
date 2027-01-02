import {
  useCallback,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type FocusEvent as ReactFocusEvent,
  type KeyboardEvent as ReactKeyboardEvent,
} from "react";
import { createPortal } from "react-dom";
import { Check, ChevronDown } from "lucide-react";

export interface GlassComboboxOption {
  value: string;
  label: string;
}

interface GlassComboboxProps {
  value: string;
  onChange: (value: string) => void;
  options: readonly GlassComboboxOption[];
  placeholder?: string;
  readOnly?: boolean;
  className?: string;
  onFocus?: (e: ReactFocusEvent<HTMLInputElement>) => void;
}

interface MenuCoords {
  top: number;
  left: number;
  width: number;
  maxHeight: number;
  openUp: boolean;
}

function normalizeVi(str: string): string {
  return str
    .normalize("NFD")
    .replace(/[\u0300-\u036f]/g, "")
    .replace(/đ/g, "d")
    .replace(/Đ/g, "D")
    .trim()
    .toLowerCase();
}

/**
 * Editable Frosted Ice-Glass combobox replacing ugly native HTML <datalist>.
 * Visually identical to GlassSelect (rounded-2xl frosted portal list, pastel-blue
 * active/hover items with checkmark, rotating ChevronDown) while preserving free-text
 * typing, Vietnamese accent-insensitive filtering, Tab flow, and OCR Click/Shift+Click.
 */
export function GlassCombobox({
  value,
  onChange,
  options,
  placeholder,
  readOnly = false,
  className = "",
  onFocus,
}: GlassComboboxProps) {
  const wrapperRef = useRef<HTMLDivElement | null>(null);
  const inputRef = useRef<HTMLInputElement | null>(null);
  const menuRef = useRef<HTMLDivElement | null>(null);
  const [open, setOpen] = useState(false);
  const [showAll, setShowAll] = useState(true);
  const [coords, setCoords] = useState<MenuCoords | null>(null);
  const [highlightIdx, setHighlightIdx] = useState<number>(-1);

  const normValue = useMemo(() => normalizeVi(value), [value]);

  const filteredOptions = useMemo(() => {
    if (showAll || !normValue) return options;
    const matched = options.filter((o) => normalizeVi(o.label).includes(normValue));
    return matched;
  }, [options, normValue, showAll]);

  const selectedIndex = useMemo(
    () => filteredOptions.findIndex((o) => normalizeVi(o.label) === normValue),
    [filteredOptions, normValue]
  );

  const updateCoords = useCallback(() => {
    const el = wrapperRef.current;
    if (!el) return;
    const rect = el.getBoundingClientRect();
    const gap = 6;
    const margin = 10;
    const spaceBelow = window.innerHeight - rect.bottom - margin;
    const spaceAbove = rect.top - margin;
    const idealMax = 264;
    const openUp = spaceBelow < 170 && spaceAbove > spaceBelow;
    const maxHeight = Math.max(120, Math.min(idealMax, (openUp ? spaceAbove : spaceBelow) - gap));
    const width = Math.max(rect.width, 180);
    const clampedLeft = Math.max(
      margin,
      Math.min(rect.left, window.innerWidth - width - margin)
    );
    const top = openUp ? rect.top - gap : rect.bottom + gap;

    setCoords({
      top,
      left: clampedLeft,
      width,
      maxHeight,
      openUp,
    });
  }, []);

  useLayoutEffect(() => {
    if (!open) return;
    updateCoords();
    setHighlightIdx(selectedIndex >= 0 ? selectedIndex : 0);
  }, [open, updateCoords, selectedIndex]);

  useEffect(() => {
    if (!open) return;

    const onPointerDown = (e: MouseEvent) => {
      const target = e.target as Node | null;
      if (!target) return;
      if (wrapperRef.current?.contains(target) || menuRef.current?.contains(target)) {
        return;
      }
      setOpen(false);
    };

    const onScrollOrResize = (e: Event) => {
      if (
        e.type === "scroll" &&
        menuRef.current &&
        e.target instanceof Node &&
        menuRef.current.contains(e.target)
      ) {
        return;
      }
      updateCoords();
    };

    document.addEventListener("mousedown", onPointerDown, true);
    window.addEventListener("resize", onScrollOrResize);
    window.addEventListener("scroll", onScrollOrResize, true);
    return () => {
      document.removeEventListener("mousedown", onPointerDown, true);
      window.removeEventListener("resize", onScrollOrResize);
      window.removeEventListener("scroll", onScrollOrResize, true);
    };
  }, [open, updateCoords]);

  useEffect(() => {
    if (!open || highlightIdx < 0 || !menuRef.current) return;
    const item = menuRef.current.querySelector<HTMLElement>(`[data-opt-idx="${highlightIdx}"]`);
    item?.scrollIntoView({ block: "nearest" });
  }, [open, highlightIdx]);

  const commitOption = (opt: GlassComboboxOption) => {
    onChange(opt.label);
    setOpen(false);
    setShowAll(true);
    inputRef.current?.focus();
  };

  const handleKeyDown = (e: ReactKeyboardEvent<HTMLInputElement>) => {
    if (readOnly) return;
    if (e.key === "ArrowDown") {
      e.preventDefault();
      if (!open) {
        setShowAll(true);
        setOpen(true);
      } else if (filteredOptions.length > 0) {
        setHighlightIdx((i) => (i + 1) % filteredOptions.length);
      }
    } else if (e.key === "ArrowUp") {
      e.preventDefault();
      if (!open) {
        setShowAll(true);
        setOpen(true);
      } else if (filteredOptions.length > 0) {
        setHighlightIdx((i) => (i - 1 + filteredOptions.length) % filteredOptions.length);
      }
    } else if (e.key === "Enter" && open && highlightIdx >= 0 && filteredOptions[highlightIdx]) {
      e.preventDefault();
      commitOption(filteredOptions[highlightIdx]);
    } else if (e.key === "Escape" && open) {
      e.preventDefault();
      setOpen(false);
    } else if (e.key === "Tab" && open) {
      setOpen(false);
    }
  };

  const shouldRenderMenu = open && !readOnly && coords && filteredOptions.length > 0;

  return (
    <div ref={wrapperRef} className="relative flex items-center">
      <input
        ref={inputRef}
        type="text"
        autoComplete="off"
        readOnly={readOnly}
        tabIndex={readOnly ? -1 : undefined}
        placeholder={placeholder}
        value={value}
        onFocus={(e) => {
          onFocus?.(e);
        }}
        onClick={() => {
          if (readOnly) return;
          setShowAll(true);
          setOpen(true);
        }}
        onChange={(e) => {
          if (readOnly) return;
          onChange(e.target.value);
          setShowAll(false);
          setOpen(true);
          setHighlightIdx(0);
        }}
        onKeyDown={handleKeyDown}
        className={`${className} pr-8 ${
          open && !readOnly ? "!border-[#6aa0f5] !bg-white ring-2 ring-[#3b72e4]/15" : ""
        }`}
      />

      {!readOnly && (
        <button
          type="button"
          tabIndex={-1}
          aria-label="Mở danh sách gợi ý"
          onMouseDown={(e) => e.preventDefault()}
          onClick={() => {
            setShowAll(true);
            setOpen((v) => !v);
            inputRef.current?.focus();
          }}
          className="absolute right-1.5 rounded-lg p-1 text-[#526785] transition hover:bg-[#edf5ff] hover:text-[#2b5fd4]"
        >
          <ChevronDown
            className={`h-3.5 w-3.5 transition-transform duration-200 ${
              open ? "rotate-180 text-[#2b5fd4]" : ""
            }`}
          />
        </button>
      )}

      {shouldRenderMenu &&
        createPortal(
          <div
            ref={menuRef}
            role="listbox"
            data-glass-select-portal="true"
            style={{
              position: "fixed",
              top: coords.top,
              left: coords.left,
              width: coords.width,
              maxWidth: Math.min(window.innerWidth - 20, Math.max(coords.width, 360)),
              transform: coords.openUp ? "translateY(-100%)" : undefined,
              zIndex: 9999,
            }}
            className="overflow-hidden rounded-2xl border border-[#c8dcf5] bg-white/95 p-1.5 backdrop-blur-xl shadow-[0_22px_48px_-12px_rgba(24,52,102,0.28),0_8px_18px_-4px_rgba(24,52,102,0.12),inset_0_1px_0_rgba(255,255,255,0.98)]"
          >
            <div
              style={{ maxHeight: coords.maxHeight }}
              className="space-y-0.5 overflow-y-auto overscroll-contain pr-0.5"
            >
              {filteredOptions.map((opt, idx) => {
                const isSelected = normalizeVi(opt.label) === normValue && normValue !== "";
                const isHighlighted = idx === highlightIdx;
                return (
                  <button
                    key={`${opt.value}-${idx}`}
                    type="button"
                    role="option"
                    data-opt-idx={idx}
                    aria-selected={isSelected}
                    onMouseDown={(e) => e.preventDefault()}
                    onMouseEnter={() => setHighlightIdx(idx)}
                    onClick={() => commitOption(opt)}
                    className={`flex w-full items-center justify-between gap-2 rounded-xl px-3 py-1.5 text-left text-xs transition-colors ${
                      isSelected
                        ? "bg-gradient-to-r from-[#d8eaff] to-[#e6f2ff] font-semibold text-[#1d4fb8] shadow-[inset_0_0_0_1px_rgba(130,178,248,0.55)]"
                        : isHighlighted
                          ? "bg-[#edf5ff] font-medium text-[#1e4aa8]"
                          : "font-medium text-[#243754] hover:bg-[#edf5ff] hover:text-[#1e4aa8]"
                    }`}
                  >
                    <span className="truncate">{opt.label}</span>
                    {isSelected && <Check className="h-3.5 w-3.5 shrink-0 text-[#2b5fd4]" />}
                  </button>
                );
              })}
            </div>
          </div>,
          document.body
        )}
    </div>
  );
}

