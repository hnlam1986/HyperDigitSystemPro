import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import * as pdfjsLib from "pdfjs-dist";
import pdfWorkerUrl from "pdfjs-dist/build/pdf.worker.min.mjs?url";
import { ChevronLeft, ChevronRight, Eye, EyeOff, Hand, Maximize2, ZoomIn, ZoomOut } from "lucide-react";
import type { OcrDocumentDetail, OcrFieldBox, OcrPageDetail } from "../types/indexing";
import { mergeFieldBoxes, type SavedFieldBoxesMap } from "../utils/fieldBoxes";

pdfjsLib.GlobalWorkerOptions.workerSrc = pdfWorkerUrl;

export interface ClickedOcrBox {
  page: number;
  bbox_norm: [number, number, number, number];
  confidence: number;
}

interface PdfBboxViewerProps {
  pdfUrl: string;
  ocrDetail: OcrDocumentDetail | null;
  customFieldBoxes?: SavedFieldBoxesMap;
  activeFieldKey: string | null;
  storageUserKey?: string;
  dimMode?: boolean;
  onSelectOcrText?: (text: string, appendShift: boolean, box: ClickedOcrBox) => void;
  onPageChange?: (currentPage: number, numPages: number) => void;
}

interface PdfPageCanvasProps {
  pdfDoc: pdfjsLib.PDFDocumentProxy;
  pageNum: number;
  scale: number;
  dimMode: boolean;
  showAllOcrBoxes: boolean;
  pageOcr: OcrPageDetail | null;
  fieldBoxes: OcrFieldBox[];
  activeFieldKey: string | null;
  wasDraggedRef: React.MutableRefObject<boolean>;
  onSelectOcrText?: (text: string, appendShift: boolean, box: ClickedOcrBox) => void;
  registerPageEl: (pageNum: number, el: HTMLDivElement | null) => void;
}

function PdfPageCanvas({
  pdfDoc,
  pageNum,
  scale,
  dimMode,
  showAllOcrBoxes,
  pageOcr,
  fieldBoxes,
  activeFieldKey,
  wasDraggedRef,
  onSelectOcrText,
  registerPageEl,
}: PdfPageCanvasProps) {
  const canvasRef = useRef<HTMLCanvasElement | null>(null);
  const [size, setSize] = useState<{ w: number; h: number }>({ w: 0, h: 0 });

  useEffect(() => {
    let cancelled = false;
    let renderTask: pdfjsLib.RenderTask | null = null;

    pdfDoc
      .getPage(pageNum)
      .then((page) => {
        if (cancelled || !canvasRef.current) return;
        const viewport = page.getViewport({ scale });
        const canvas = canvasRef.current;
        const ctx = canvas.getContext("2d");
        if (!ctx) return;

        canvas.width = Math.floor(viewport.width);
        canvas.height = Math.floor(viewport.height);
        setSize({ w: canvas.width, h: canvas.height });

        renderTask = page.render({ canvasContext: ctx, viewport });
        return renderTask.promise;
      })
      .catch((err) => {
        if (!cancelled && err?.name !== "RenderingCancelledException") {
          console.warn("PDF page render error:", err);
        }
      });

    return () => {
      cancelled = true;
      if (renderTask) renderTask.cancel();
    };
  }, [pdfDoc, pageNum, scale]);

  const handleOcrClick = (
    e: React.MouseEvent,
    text: string,
    bbox_norm: [number, number, number, number],
    confidence: number
  ) => {
    e.stopPropagation();
    if (wasDraggedRef.current) return;
    onSelectOcrText?.(text, e.shiftKey, { page: pageNum, bbox_norm, confidence });
  };

  return (
    <div
      ref={(el) => registerPageEl(pageNum, el)}
      data-page-num={pageNum}
      className="flex flex-col items-center"
    >
      <div className="mb-1 text-[10px] font-mono text-slate-500">Trang {pageNum}</div>
      <div
        className="relative shadow-2xl ring-1 ring-slate-300"
        style={{
          width: size.w || "auto",
          height: size.h || "auto",
          filter: dimMode ? "brightness(0.88) contrast(1.04)" : undefined,
        }}
      >
        <canvas ref={canvasRef} className="block select-none bg-white" draggable={false} />

        {showAllOcrBoxes &&
          size.w > 0 &&
          pageOcr?.lines?.map((line, idx) => {
            const [x1, y1, x2, y2] = line.bbox_norm;
            return (
              <button
                key={idx}
                type="button"
                tabIndex={-1}
                onMouseDown={(e) => {
                  // Prevent stealing focus from active metadata textbox so caret position is preserved
                  e.preventDefault();
                }}
                onClick={(e) => handleOcrClick(e, line.text, line.bbox_norm, line.confidence)}
                title={`Click: điền | Shift+Click: chèn tại con trỏ — ${line.text} (${Math.round(
                  line.confidence * 100
                )}%)`}
                className="absolute border border-sky-400/35 bg-sky-400/5 transition hover:border-sky-400 hover:bg-sky-400/25"
                style={{
                  left: `${x1 * 100}%`,
                  top: `${y1 * 100}%`,
                  width: `${Math.max(0.5, (x2 - x1) * 100)}%`,
                  height: `${Math.max(0.5, (y2 - y1) * 100)}%`,
                }}
              />
            );
          })}

        {size.w > 0 &&
          fieldBoxes.map((fb, idx) => {
            const [x1, y1, x2, y2] = fb.bbox_norm;
            const isFocused = fb.field_key === activeFieldKey;
            // When raw OCR boxes are visible, keep highlight overlays pointer-events-none
            // so clicks always hit the exact verbatim OCR line underneath (never stripped fieldBox.text)
            const passThrough = showAllOcrBoxes && Boolean(pageOcr?.lines?.length);
            return (
              <div
                key={`${fb.field_key}-${idx}`}
                onMouseDown={passThrough ? undefined : (e) => e.preventDefault()}
                onClick={passThrough ? undefined : (e) => handleOcrClick(e, fb.text, fb.bbox_norm, fb.confidence)}
                title={passThrough ? undefined : `${fb.field_key}: ${fb.text} (Shift+Click để chèn tại con trỏ)`}
                className={`absolute rounded-xs transition ${
                  passThrough ? "pointer-events-none" : "cursor-pointer"
                } ${
                  isFocused
                    ? "z-20 border-2 border-amber-500 bg-amber-400/35 shadow-[0_0_16px_rgba(245,158,11,0.75)] ring-4 ring-amber-400/40"
                    : "z-10 border border-emerald-500/70 bg-emerald-400/15"
                }`}
                style={{
                  left: `${x1 * 100}%`,
                  top: `${y1 * 100}%`,
                  width: `${Math.max(1, (x2 - x1) * 100)}%`,
                  height: `${Math.max(1, (y2 - y1) * 100)}%`,
                }}
              />
            );
          })}
      </div>
    </div>
  );
}

export function PdfBboxViewer({
  pdfUrl,
  ocrDetail,
  customFieldBoxes,
  activeFieldKey,
  storageUserKey = "default",
  dimMode = false,
  onSelectOcrText,
  onPageChange,
}: PdfBboxViewerProps) {
  const scaleStorageKey = `hyperdigit.pdfViewer.scale:${storageUserKey || "default"}`;

  const readSavedScale = useCallback((key: string): number | null => {
    try {
      const raw = window.localStorage.getItem(key);
      if (raw) {
        const num = Number(raw);
        if (!Number.isNaN(num) && num >= 0.4 && num <= 2.6) {
          return num;
        }
      }
    } catch {
      // Ignore storage errors
    }
    return null;
  }, []);

  const effectiveFieldBoxes = useMemo(
    () => mergeFieldBoxes(ocrDetail?.field_boxes, customFieldBoxes),
    [ocrDetail?.field_boxes, customFieldBoxes]
  );
  const scrollContainerRef = useRef<HTMLDivElement | null>(null);
  const pageElsRef = useRef<Map<number, HTMLDivElement>>(new Map());
  const dragStateRef = useRef<{
    active: boolean;
    startX: number;
    startY: number;
    scrollLeft: number;
    scrollTop: number;
  }>({ active: false, startX: 0, startY: 0, scrollLeft: 0, scrollTop: 0 });
  const wasDraggedRef = useRef(false);

  const [pdfDoc, setPdfDoc] = useState<pdfjsLib.PDFDocumentProxy | null>(null);
  const [currentPage, setCurrentPage] = useState(1);
  const [numPages, setNumPages] = useState(1);
  const [scale, setScale] = useState<number>(() => readSavedScale(scaleStorageKey) ?? 1.0);
  const hasUserScaleRef = useRef<boolean>(readSavedScale(scaleStorageKey) !== null);
  const [showAllOcrBoxes, setShowAllOcrBoxes] = useState(true);
  const [isDragging, setIsDragging] = useState(false);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const updateUserScale = useCallback(
    (updater: (prev: number) => number) => {
      hasUserScaleRef.current = true;
      setScale((prev) => {
        const next = Math.max(0.4, Math.min(2.6, Number(updater(prev).toFixed(2))));
        try {
          window.localStorage.setItem(scaleStorageKey, String(next));
        } catch {
          // Ignore
        }
        return next;
      });
    },
    [scaleStorageKey]
  );

  const applyFitScreen = useCallback(
    async (doc: pdfjsLib.PDFDocumentProxy, persist = false) => {
      const container = scrollContainerRef.current;
      if (!container) return;
      try {
        const page1 = await doc.getPage(1);
        const baseVp = page1.getViewport({ scale: 1 });
        const availW = Math.max(200, container.clientWidth - 40);
        const availH = Math.max(200, container.clientHeight - 56);
        const fit = Math.min(availW / baseVp.width, availH / baseVp.height);
        const clamped = Math.max(0.4, Math.min(2.6, Number(fit.toFixed(2))));
        setScale(clamped);
        if (persist) {
          hasUserScaleRef.current = true;
          try {
            window.localStorage.setItem(scaleStorageKey, String(clamped));
          } catch {
            // Ignore
          }
        }
      } catch {
        // Ignore fit calculation errors
      }
    },
    [scaleStorageKey]
  );

  const registerPageEl = useCallback((pageNum: number, el: HTMLDivElement | null) => {
    if (el) pageElsRef.current.set(pageNum, el);
    else pageElsRef.current.delete(pageNum);
  }, []);

  const scrollToPage = useCallback((targetPage: number) => {
    const container = scrollContainerRef.current;
    const el = pageElsRef.current.get(targetPage);
    if (container && el) {
      const containerRect = container.getBoundingClientRect();
      const elRect = el.getBoundingClientRect();
      const targetTop = Math.max(0, container.scrollTop + (elRect.top - containerRect.top) - 12);
      container.scrollTo({ top: targetTop, behavior: "smooth" });
      setCurrentPage(targetPage);
    }
  }, []);

  useEffect(() => {
    onPageChange?.(currentPage, numPages);
  }, [currentPage, numPages, onPageChange]);

  // Load PDF document when URL changes
  useEffect(() => {
    let cancelled = false;
    setLoading(true);
    setError(null);
    setCurrentPage(1);

    const task = pdfjsLib.getDocument({ url: pdfUrl, withCredentials: false });
    task.promise
      .then((doc) => {
        if (cancelled) {
          void doc.destroy();
          return;
        }
        setPdfDoc(doc);
        setNumPages(doc.numPages);
        if (!hasUserScaleRef.current) {
          void applyFitScreen(doc, false);
        }
        if (scrollContainerRef.current) {
          scrollContainerRef.current.scrollTop = 0;
        }
      })
      .catch((err) => {
        if (!cancelled) {
          setError(err instanceof Error ? err.message : "Không thể tải PDF/A.");
          setPdfDoc(null);
        }
      })
      .finally(() => {
        if (!cancelled) setLoading(false);
      });

    return () => {
      cancelled = true;
      void task.destroy();
    };
  }, [pdfUrl]);

  // Smoothly scroll directly to the focused field's OCR bounding box on its page
  useEffect(() => {
    if (!activeFieldKey || !effectiveFieldBoxes.length) return;
    const matched = effectiveFieldBoxes.find((b) => b.field_key === activeFieldKey);
    if (!matched || matched.page < 1 || matched.page > numPages) return;

    const container = scrollContainerRef.current;
    const el = pageElsRef.current.get(matched.page);
    if (container && el) {
      const containerRect = container.getBoundingClientRect();
      const elRect = el.getBoundingClientRect();
      const boxY = matched.bbox_norm[1] ?? 0;
      const boxOffsetInPage = elRect.height * boxY;
      const targetTop = Math.max(
        0,
        container.scrollTop + (elRect.top - containerRect.top) + boxOffsetInPage - containerRect.height * 0.35
      );
      container.scrollTo({ top: targetTop, behavior: "smooth" });
      setCurrentPage(matched.page);
    } else {
      scrollToPage(matched.page);
    }
  }, [activeFieldKey, effectiveFieldBoxes, numPages, scrollToPage]);

  // Isolated wheel handler: Ctrl+Wheel zooms PDF smoothly, normal wheel scrolls ONLY inside PDF container
  useEffect(() => {
    const container = scrollContainerRef.current;
    if (!container) return;

    const onWheel = (e: WheelEvent) => {
      if (e.ctrlKey || e.metaKey) {
        e.preventDefault();
        e.stopPropagation();
        const delta = e.deltaY < 0 ? 0.12 : -0.12;
        updateUserScale((prev) => prev + delta);
      } else {
        e.stopPropagation();
      }
    };

    container.addEventListener("wheel", onWheel, { passive: false });
    return () => container.removeEventListener("wheel", onWheel);
  }, [updateUserScale]);

  // Track visible page while continuously scrolling
  const handleScroll = () => {
    const container = scrollContainerRef.current;
    if (!container) return;
    const containerRect = container.getBoundingClientRect();
    const threshold = containerRect.height * 0.35;
    let visiblePage = 1;
    for (let p = 1; p <= numPages; p++) {
      const el = pageElsRef.current.get(p);
      if (el) {
        const relTop = el.getBoundingClientRect().top - containerRect.top;
        if (relTop <= threshold) {
          visiblePage = p;
        }
      }
    }
    setCurrentPage(visiblePage);
  };

  // Drag-to-pan handlers
  const handleMouseDown = (e: React.MouseEvent<HTMLDivElement>) => {
    if (e.button !== 0) return;
    const container = scrollContainerRef.current;
    if (!container) return;
    wasDraggedRef.current = false;
    dragStateRef.current = {
      active: true,
      startX: e.clientX,
      startY: e.clientY,
      scrollLeft: container.scrollLeft,
      scrollTop: container.scrollTop,
    };
  };

  const handleMouseMove = (e: React.MouseEvent<HTMLDivElement>) => {
    const st = dragStateRef.current;
    if (!st.active) return;
    const dx = e.clientX - st.startX;
    const dy = e.clientY - st.startY;
    if (Math.abs(dx) > 4 || Math.abs(dy) > 4) {
      wasDraggedRef.current = true;
      if (!isDragging) setIsDragging(true);
      const container = scrollContainerRef.current;
      if (container) {
        container.scrollLeft = st.scrollLeft - dx;
        container.scrollTop = st.scrollTop - dy;
      }
    }
  };

  const handleMouseUpOrLeave = () => {
    dragStateRef.current.active = false;
    if (isDragging) setIsDragging(false);
    window.setTimeout(() => {
      wasDraggedRef.current = false;
    }, 0);
  };

  const pageNumbers = Array.from({ length: numPages }, (_, i) => i + 1);

  return (
    <div className="flex h-full min-h-0 flex-col overflow-hidden bg-white/55">
      {/* Toolbar */}
      <div className="flex flex-wrap items-center justify-between gap-2 border-b border-[#d4e2f3] bg-white/75 px-3 py-2 text-xs backdrop-blur-md">
        <div className="flex items-center gap-1.5">
          <button
            type="button"
            disabled={currentPage <= 1}
            onClick={() => scrollToPage(Math.max(1, currentPage - 1))}
            className="btn-glass rounded-lg p-1 transition disabled:opacity-40"
            title="Trang trước"
          >
            <ChevronLeft className="h-4 w-4" />
          </button>
          <span className="whitespace-nowrap px-2 font-mono font-semibold text-[#1c2b45]">
            Trang {currentPage} / {numPages}
          </span>
          <button
            type="button"
            disabled={currentPage >= numPages}
            onClick={() => scrollToPage(Math.min(numPages, currentPage + 1))}
            className="btn-glass rounded-lg p-1 transition disabled:opacity-40"
            title="Trang sau"
          >
            <ChevronRight className="h-4 w-4" />
          </button>
        </div>

        <div className="flex items-center gap-1.5">
          {ocrDetail && (
            <span className="hidden items-center gap-1 whitespace-nowrap text-[10px] text-[#5d728f] xl:inline-flex">
              <Hand className="h-3 w-3" /> Kéo để di chuyển • Ctrl+Cuộn: Zoom • Shift+Click OCR: Chèn
            </span>
          )}
          <button
            type="button"
            onClick={() => updateUserScale((s) => s - 0.15)}
            className="btn-glass rounded-lg p-1 transition"
            title="Thu nhỏ"
          >
            <ZoomOut className="h-4 w-4" />
          </button>
          <span className="w-12 text-center font-mono font-semibold text-[#1c2b45]">
            {Math.round(scale * 100)}%
          </span>
          <button
            type="button"
            onClick={() => updateUserScale((s) => s + 0.15)}
            className="btn-glass rounded-lg p-1 transition"
            title="Phóng to"
          >
            <ZoomIn className="h-4 w-4" />
          </button>
          <button
            type="button"
            disabled={!pdfDoc}
            onClick={() => {
              if (pdfDoc) void applyFitScreen(pdfDoc, true);
            }}
            className="btn-glass rounded-lg p-1 transition disabled:opacity-40"
            title="Vừa khung màn hình (Fit Screen)"
          >
            <Maximize2 className="h-4 w-4" />
          </button>

          {ocrDetail && (
            <button
              type="button"
              onClick={() => setShowAllOcrBoxes((v) => !v)}
              className={`ml-1 inline-flex shrink-0 items-center gap-1 whitespace-nowrap rounded-lg border px-2.5 py-1 text-[11px] font-semibold transition ${
                showAllOcrBoxes
                  ? "border-[#7ca7ee] bg-gradient-to-b from-[#edf4ff] to-[#dfecff] text-[#2254c5] shadow-[0_3px_8px_-3px_rgba(37,88,196,0.28)]"
                  : "btn-glass text-[#5b708d]"
              }`}
            >
              {showAllOcrBoxes ? <Eye className="h-3.5 w-3.5" /> : <EyeOff className="h-3.5 w-3.5" />}
              Khung OCR
            </button>
          )}
        </div>
      </div>

      {/* Continuous Scrollable & Draggable PDF Canvas Stack */}
      <div
        ref={scrollContainerRef}
        onScroll={handleScroll}
        onMouseDown={handleMouseDown}
        onMouseMove={handleMouseMove}
        onMouseUp={handleMouseUpOrLeave}
        onMouseLeave={handleMouseUpOrLeave}
        className={`relative min-h-0 flex-1 overflow-auto overscroll-contain bg-[#dae5f3]/70 p-4 ${
          isDragging ? "cursor-grabbing select-none" : "cursor-grab"
        }`}
      >
        {loading && (
          <div className="py-12 text-center text-sm text-slate-500">
            Đang tải PDF/A-2b từ RustFS...
          </div>
        )}
        {error && (
          <div className="rounded-lg border border-rose-200 bg-rose-50 p-4 text-xs text-rose-700">
            {error}
          </div>
        )}

        {pdfDoc && (
          <div className="flex w-max min-w-full flex-col items-center gap-5 pb-8">
            {pageNumbers.map((pNum) => {
              const pageOcr =
                ocrDetail?.pages?.find((p) => p.doc_page_index === pNum) ||
                ocrDetail?.pages?.[pNum - 1] ||
                null;
              const pageFieldBoxes = effectiveFieldBoxes.filter((b) => b.page === pNum);
              return (
                <PdfPageCanvas
                  key={pNum}
                  pdfDoc={pdfDoc}
                  pageNum={pNum}
                  scale={scale}
                  dimMode={dimMode}
                  showAllOcrBoxes={showAllOcrBoxes}
                  pageOcr={pageOcr}
                  fieldBoxes={pageFieldBoxes}
                  activeFieldKey={activeFieldKey}
                  wasDraggedRef={wasDraggedRef}
                  onSelectOcrText={onSelectOcrText}
                  registerPageEl={registerPageEl}
                />
              );
            })}
          </div>
        )}
      </div>
    </div>
  );
}
