import { type ReactNode, useCallback, useEffect, useLayoutEffect, useRef, useState } from "react";

export interface SlidingTabItem<T extends string> {
  key: T;
  label: string;
  icon?: ReactNode;
}

interface SlidingPillTabsProps<T extends string> {
  items: readonly SlidingTabItem<T>[];
  activeKey: T;
  onChange: (key: T) => void;
  variant?: "pill" | "brand";
  nowrap?: boolean;
  compact?: boolean;
}

interface PillRect {
  left: number;
  top: number;
  width: number;
  height: number;
  ready: boolean;
}

/**
 * Navigation tab bar whose active indicator smoothly glides toward
 * whichever tab the pointer hovers over, and springs back to the active tab on mouse leave.
 * - variant="pill": frosted-white pill inside an ice-blue glass track (Ops sub-tabs)
 * - variant="brand": royal-blue gradient pill over clean top module nav
 */
export function SlidingPillTabs<T extends string>({
  items,
  activeKey,
  onChange,
  variant = "pill",
  nowrap = false,
  compact = false,
}: SlidingPillTabsProps<T>) {
  const containerRef = useRef<HTMLDivElement | null>(null);
  const btnRefs = useRef<Record<string, HTMLButtonElement | null>>({});
  const [hoveredKey, setHoveredKey] = useState<T | null>(null);
  const [pill, setPill] = useState<PillRect>({
    left: 0,
    top: 0,
    width: 0,
    height: 0,
    ready: false,
  });

  const targetKey = hoveredKey ?? activeKey;

  const measureTarget = useCallback((key: T) => {
    const el = btnRefs.current[key];
    if (!el) return;
    setPill({
      left: el.offsetLeft,
      top: el.offsetTop,
      width: el.offsetWidth,
      height: el.offsetHeight,
      ready: true,
    });
  }, []);

  // Re-measure whenever target tab or dynamic badge labels / permitted items change
  const labelsSignature = items.map((it) => `${it.key}:${it.label}`).join("|");
  useLayoutEffect(() => {
    measureTarget(targetKey);
  }, [targetKey, labelsSignature, measureTarget]);

  useEffect(() => {
    const container = containerRef.current;
    if (!container || typeof ResizeObserver === "undefined") return;
    const ro = new ResizeObserver(() => measureTarget(targetKey));
    ro.observe(container);
    return () => ro.disconnect();
  }, [targetKey, measureTarget]);

  const isBrand = variant === "brand";

  return (
    <div
      ref={containerRef}
      onMouseLeave={() => setHoveredKey(null)}
      className={
        isBrand
          ? `relative inline-flex ${nowrap ? "flex-nowrap" : "flex-wrap"} items-center gap-1 text-xs`
          : `glass-tabs-track relative inline-flex ${nowrap ? "flex-nowrap" : "flex-wrap"} items-center gap-1 rounded-full p-1`
      }
    >
      {/* Gliding active pill */}
      <span
        aria-hidden="true"
        className={
          isBrand
            ? "btn-brand-active pointer-events-none absolute top-0 left-0 rounded-lg"
            : "pointer-events-none absolute top-0 left-0 rounded-full bg-white/95 shadow-[0_4px_14px_-3px_rgba(37,88,196,0.28),0_1px_4px_rgba(22,48,92,0.1)]"
        }
        style={{
          transform: `translate3d(${pill.left}px, ${pill.top}px, 0)`,
          width: pill.width,
          height: pill.height,
          opacity: pill.ready ? 1 : 0,
          transition: pill.ready
            ? "transform 280ms cubic-bezier(0.22, 1, 0.36, 1), width 280ms cubic-bezier(0.22, 1, 0.36, 1), height 280ms cubic-bezier(0.22, 1, 0.36, 1), opacity 150ms ease"
            : "none",
        }}
      />

      {items.map((item) => {
        const isHighlighted = targetKey === item.key;
        const isSelected = activeKey === item.key;
        return (
          <button
            key={item.key}
            ref={(el) => {
              btnRefs.current[item.key] = el;
            }}
            type="button"
            onMouseEnter={() => setHoveredKey(item.key)}
            onFocus={() => setHoveredKey(item.key)}
            onBlur={() => setHoveredKey(null)}
            onClick={() => onChange(item.key)}
            className={
              isBrand
                ? `relative z-10 inline-flex shrink-0 items-center gap-1.5 whitespace-nowrap rounded-lg px-3 py-1 font-semibold transition-colors duration-200 ${
                    isHighlighted
                      ? "text-white"
                      : isSelected
                        ? "text-[#2b5fd4]"
                        : "text-[#4c617f] hover:text-white"
                  }`
                : `relative z-10 inline-flex shrink-0 items-center gap-1.5 whitespace-nowrap rounded-full ${
                    compact ? "px-3 py-1.5" : "px-4 py-1.5"
                  } text-xs font-semibold transition-colors duration-200 ${
                    isHighlighted
                      ? "text-[#2b5fd4]"
                      : isSelected
                        ? "text-[#2b5fd4]/85"
                        : "text-[#475d7b] hover:text-[#162742]"
                  }`
            }
          >
            {item.icon}
            {item.label}
          </button>
        );
      })}
    </div>
  );
}
