import {
  useCallback,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type KeyboardEvent as ReactKeyboardEvent,
  type MouseEvent as ReactMouseEvent,
} from "react";
import { createPortal } from "react-dom";
import { Check, ChevronDown } from "lucide-react";

export interface GlassSelectOption<T extends string = string> {
  value: T;
  label: string;
  disabled?: boolean;
}

interface GlassSelectProps<T extends string = string> {
  value: T;
  onChange: (value: T) => void;
  options: readonly GlassSelectOption<T>[];
  placeholder?: string;
  disabled?: boolean;
  className?: string;
  menuClassName?: string;
  size?: "xs" | "sm" | "md";
  stopPropagation?: boolean;
  ariaLabel?: string;
}

interface MenuCoords {
  top: number;
  left: number;
  minWidth: number;
  maxHeight: number;
  openUp: boolean;
}

/**
 * Custom Frosted Ice-Glass dropdown replacing native OS <select>.
 * Renders a rounded translucent list via React Portal (never clipped by overflow-hidden)
 * with pastel-blue selected & hover states and full keyboard navigation.
 */
export function GlassSelect<T extends string = string>({
  value,
  onChange,
  options,
  placeholder = "Chọn...",
  disabled = false,
  className = "",
  menuClassName = "",
  size = "sm",
  stopPropagation = false,
  ariaLabel,
}: GlassSelectProps<T>) {
  const triggerRef = useRef<HTMLButtonElement | null>(null);
  const menuRef = useRef<HTMLDivElement | null>(null);
  const [open, setOpen] = useState(false);
  const [coords, setCoords] = useState<MenuCoords | null>(null);
  const [highlightIdx, setHighlightIdx] = useState<number>(-1);

  const selectedOption = useMemo(
    () => options.find((o) => o.value === value) ?? null,
    [options, value]
  );

  const selectedIndex = useMemo(
    () => options.findIndex((o) => o.value === value),
    [options, value]
  );

  const updateCoords = useCallback(() => {
    const btn = triggerRef.current;
    if (!btn) return;
    const rect = btn.getBoundingClientRect();
    const gap = 6;
    const margin = 10;
    const spaceBelow = window.innerHeight - rect.bottom - margin;
    const spaceAbove = rect.top - margin;
    const idealMax = 264;
    const openUp = spaceBelow < 170 && spaceAbove > spaceBelow;
    const maxHeight = Math.max(120, Math.min(idealMax, (openUp ? spaceAbove : spaceBelow) - gap));
    const minWidth = Math.max(rect.width, 140);
    const clampedLeft = Math.max(
      margin,
      Math.min(rect.left, window.innerWidth - minWidth - margin)
    );
    const top = openUp ? rect.top - gap : rect.bottom + gap;

    setCoords({
      top,
      left: clampedLeft,
      minWidth,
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
      if (triggerRef.current?.contains(target) || menuRef.current?.contains(target)) {
        return;
      }
      setOpen(false);
    };

    const onScrollOrResize = (e: Event) => {
      if (e.type === "scroll" && menuRef.current && e.target instanceof Node && menuRef.current.contains(e.target)) {
        return;
      }
      updateCoords();
    };

    const onKeyDownGlobal = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        setOpen(false);
        triggerRef.current?.focus();
      }
    };

    document.addEventListener("mousedown", onPointerDown, true);
    window.addEventListener("resize", onScrollOrResize);
    window.addEventListener("scroll", onScrollOrResize, true);
    document.addEventListener("keydown", onKeyDownGlobal);
    return () => {
      document.removeEventListener("mousedown", onPointerDown, true);
      window.removeEventListener("resize", onScrollOrResize);
      window.removeEventListener("scroll", onScrollOrResize, true);
      document.removeEventListener("keydown", onKeyDownGlobal);
    };
  }, [open, updateCoords]);

  useEffect(() => {
    if (!open || highlightIdx < 0 || !menuRef.current) return;
    const item = menuRef.current.querySelector<HTMLElement>(`[data-opt-idx="${highlightIdx}"]`);
    item?.scrollIntoView({ block: "nearest" });
  }, [open, highlightIdx]);

  const commitValue = (opt: GlassSelectOption<T>) => {
    if (opt.disabled) return;
    onChange(opt.value);
    setOpen(false);
    triggerRef.current?.focus();
  };

  const handleTriggerClick = (e: ReactMouseEvent<HTMLButtonElement>) => {
    if (stopPropagation) e.stopPropagation();
    if (disabled) return;
    setOpen((prev) => !prev);
  };

  const moveHighlight = (delta: number) => {
    if (options.length === 0) return;
    let next = highlightIdx < 0 ? (delta > 0 ? 0 : options.length - 1) : highlightIdx;
    for (let step = 0; step < options.length; step++) {
      next = (next + delta + options.length) % options.length;
      if (!options[next].disabled) {
        setHighlightIdx(next);
        return;
      }
    }
  };

  const handleKeyDown = (e: ReactKeyboardEvent<HTMLButtonElement>) => {
    if (disabled) return;
    if (e.key === "ArrowDown") {
      e.preventDefault();
      if (!open) setOpen(true);
      else moveHighlight(1);
    } else if (e.key === "ArrowUp") {
      e.preventDefault();
      if (!open) setOpen(true);
      else moveHighlight(-1);
    } else if (e.key === "Enter" || e.key === " ") {
      e.preventDefault();
      if (!open) {
        setOpen(true);
      } else if (highlightIdx >= 0 && options[highlightIdx]) {
        commitValue(options[highlightIdx]);
      }
    } else if (e.key === "Escape" && open) {
      e.preventDefault();
      setOpen(false);
    } else if (e.key === "Tab" && open) {
      setOpen(false);
    }
  };

  const sizePadding =
    size === "xs"
      ? "px-2.5 py-1 text-[11px]"
      : size === "md"
        ? "px-3 py-2 text-xs"
        : "px-3 py-1.5 text-xs";

  return (
    <>
      <button
        ref={triggerRef}
        type="button"
        disabled={disabled}
        aria-haspopup="listbox"
        aria-expanded={open}
        aria-label={ariaLabel}
        onClick={handleTriggerClick}
        onKeyDown={handleKeyDown}
        className={`glass-subcard inline-flex items-center justify-between gap-2 rounded-xl text-left text-[#13223b] transition focus:border-[#3b72e4] focus:outline-none disabled:cursor-not-allowed disabled:opacity-55 ${sizePadding} ${
          open ? "!border-[#6aa0f5] !bg-white ring-2 ring-[#3b72e4]/15" : "hover:border-[#b7d0f2]"
        } ${className}`}
      >
        <span className="min-w-0 flex-1 truncate">
          {selectedOption ? selectedOption.label : <span className="text-[#7c91ae]">{placeholder}</span>}
        </span>
        <ChevronDown
          className={`h-3.5 w-3.5 shrink-0 text-[#526785] transition-transform duration-200 ${
            open ? "rotate-180 text-[#2b5fd4]" : ""
          }`}
        />
      </button>

      {open &&
        coords &&
        createPortal(
          <div
            ref={menuRef}
            role="listbox"
            data-glass-select-portal="true"
            onClick={(e) => {
              if (stopPropagation) e.stopPropagation();
            }}
            style={{
              position: "fixed",
              top: coords.top,
              left: coords.left,
              minWidth: coords.minWidth,
              maxWidth: Math.min(window.innerWidth - 20, Math.max(coords.minWidth, 380)),
              transform: coords.openUp ? "translateY(-100%)" : undefined,
              zIndex: 9999,
            }}
            className={`overflow-hidden rounded-2xl border border-[#c8dcf5] bg-white/95 p-1.5 backdrop-blur-xl shadow-[0_22px_48px_-12px_rgba(24,52,102,0.28),0_8px_18px_-4px_rgba(24,52,102,0.12),inset_0_1px_0_rgba(255,255,255,0.98)] ${menuClassName}`}
          >
            <div
              style={{ maxHeight: coords.maxHeight }}
              className="space-y-0.5 overflow-y-auto overscroll-contain pr-0.5"
            >
              {options.length === 0 ? (
                <div className="px-3 py-2 text-center text-xs text-[#6f84a1]">Không có lựa chọn</div>
              ) : (
                options.map((opt, idx) => {
                  const isSelected = opt.value === value;
                  const isHighlighted = idx === highlightIdx;
                  return (
                    <button
                      key={`${opt.value}-${idx}`}
                      type="button"
                      role="option"
                      data-opt-idx={idx}
                      aria-selected={isSelected}
                      disabled={opt.disabled}
                      onMouseEnter={() => setHighlightIdx(idx)}
                      onClick={(e) => {
                        if (stopPropagation) e.stopPropagation();
                        commitValue(opt);
                      }}
                      className={`flex w-full items-center justify-between gap-2 rounded-xl px-3 py-1.5 text-left text-xs transition-colors ${
                        opt.disabled
                          ? "cursor-not-allowed opacity-45"
                          : isSelected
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
                })
              )}
            </div>
          </div>,
          document.body
        )}
    </>
  );
}

