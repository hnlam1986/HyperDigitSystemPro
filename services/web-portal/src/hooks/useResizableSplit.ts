import { useCallback, useEffect, useRef, useState } from "react";

export function useResizableSplit(
  storageKey: string,
  defaultPct = 50,
  minPct = 24,
  maxPct = 76,
  minLeftPx = 0,
  minRightPx = 0
) {
  const containerRef = useRef<HTMLDivElement | null>(null);

  const clampForWidth = useCallback(
    (pct: number, width: number): number => {
      let lo = minPct;
      let hi = maxPct;
      if (width > 0) {
        if (minLeftPx > 0) {
          lo = Math.max(lo, (minLeftPx / width) * 100);
        }
        if (minRightPx > 0) {
          hi = Math.min(hi, ((width - minRightPx) / width) * 100);
        }
        if (hi < lo) {
          hi = lo;
        }
      }
      return Math.max(lo, Math.min(hi, Number(pct.toFixed(2))));
    },
    [minPct, maxPct, minLeftPx, minRightPx]
  );

  const readSaved = useCallback(
    (key: string): number => {
      try {
        const saved = window.localStorage.getItem(key);
        if (saved) {
          const num = Number(saved);
          if (!Number.isNaN(num) && num >= minPct && num <= maxPct) {
            return num;
          }
        }
      } catch {
        // Ignore storage errors
      }
      return defaultPct;
    },
    [defaultPct, minPct, maxPct]
  );

  const [leftPct, setLeftPct] = useState<number>(() => readSaved(storageKey));
  const [isResizing, setIsResizing] = useState(false);

  // Reload split position when user / storageKey changes
  useEffect(() => {
    const saved = readSaved(storageKey);
    const width = containerRef.current?.getBoundingClientRect().width ?? 0;
    setLeftPct(clampForWidth(saved, width));
  }, [storageKey, readSaved, clampForWidth]);

  // Enforce minLeftPx / minRightPx whenever container mounts or resizes
  useEffect(() => {
    const el = containerRef.current;
    if (!el || (minLeftPx <= 0 && minRightPx <= 0)) return;
    const syncClamp = () => {
      const width = el.getBoundingClientRect().width;
      if (width <= 0) return;
      setLeftPct((cur) => {
        const next = clampForWidth(cur, width);
        return Math.abs(next - cur) > 0.05 ? next : cur;
      });
    };
    syncClamp();
    if (typeof ResizeObserver === "undefined") return;
    const ro = new ResizeObserver(syncClamp);
    ro.observe(el);
    return () => ro.disconnect();
  }, [minLeftPx, minRightPx, clampForWidth]);

  const startResize = useCallback((e: React.MouseEvent) => {
    e.preventDefault();
    setIsResizing(true);
  }, []);

  const resetSplit = useCallback(() => {
    const width = containerRef.current?.getBoundingClientRect().width ?? 0;
    const next = clampForWidth(defaultPct, width);
    setLeftPct(next);
    try {
      window.localStorage.setItem(storageKey, String(next));
    } catch {
      // Ignore
    }
  }, [defaultPct, storageKey, clampForWidth]);

  useEffect(() => {
    if (!isResizing) return;

    const onMouseMove = (e: MouseEvent) => {
      const el = containerRef.current;
      if (!el) return;
      const rect = el.getBoundingClientRect();
      if (rect.width <= 0) return;
      const rawPct = ((e.clientX - rect.left) / rect.width) * 100;
      const clamped = clampForWidth(rawPct, rect.width);
      setLeftPct(clamped);
      try {
        window.localStorage.setItem(storageKey, String(clamped));
      } catch {
        // Ignore
      }
    };

    const onMouseUp = () => {
      setIsResizing(false);
    };

    window.addEventListener("mousemove", onMouseMove);
    window.addEventListener("mouseup", onMouseUp);
    document.body.style.cursor = "col-resize";
    document.body.style.userSelect = "none";

    return () => {
      window.removeEventListener("mousemove", onMouseMove);
      window.removeEventListener("mouseup", onMouseUp);
      document.body.style.cursor = "";
      document.body.style.userSelect = "";
    };
  }, [isResizing, clampForWidth, storageKey]);

  return { containerRef, leftPct, isResizing, startResize, resetSplit };
}

