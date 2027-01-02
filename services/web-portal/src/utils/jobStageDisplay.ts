export interface JobStageStyle {
  label: string;
  badgeClass: string;
  dotClass: string | null;
}

/**
 * Shared stage badge & color mapping used by BOTH Ops Dashboard (App.tsx)
 * and Batch Scan Management (BatchManagementModule.tsx) so status pills,
 * capitalization, colors, and progress bars are 100% identical across pages.
 */
export function getJobStageStyle(
  status: string,
  currentStage?: string | null,
  options?: { completedLabel?: string }
): JobStageStyle {
  const normStatus = (status || "").toUpperCase();

  if (normStatus === "COMPLETED") {
    return {
      label: options?.completedLabel ?? "COMPLETED",
      badgeClass: "badge-mint",
      dotClass: null,
    };
  }
  if (normStatus === "RESET") {
    return {
      label: "Đã Reset (chờ Re-OCR)",
      badgeClass: "glass-chip text-[#4d6280]",
      dotClass: null,
    };
  }
  if (normStatus === "FAILED") {
    return {
      label: "FAILED",
      badgeClass:
        "border border-[#f1b6c2] bg-gradient-to-b from-[#fef0f3] to-[#fce3e8] text-[#b82848]",
      dotClass: null,
    };
  }
  if (normStatus === "CANCELLED" || normStatus === "CANCEL_REQUESTED") {
    return {
      label: normStatus,
      badgeClass:
        "border border-[#f2d08c] bg-gradient-to-b from-[#fff8e6] to-[#fef0cf] text-[#a56108]",
      dotClass: null,
    };
  }
  if (normStatus === "QUEUED") {
    return {
      label: "QUEUED",
      badgeClass: "border border-[#f2d08c] bg-[#fff8e6] text-[#a56108]",
      dotClass: "bg-amber-500",
    };
  }

  if (normStatus === "PROCESSING") {
    const raw = (currentStage || "OCR").trim();
    const upper = raw.toUpperCase();

    if (upper === "OCR") {
      return {
        label: "OCR",
        badgeClass: "bg-blue-50 text-blue-700 ring-1 ring-blue-200",
        dotClass: "bg-blue-500",
      };
    }
    if (upper.includes("SPLIT")) {
      return {
        label: "SPLIT + Metadata",
        badgeClass: "bg-violet-50 text-violet-700 ring-1 ring-violet-200",
        dotClass: "bg-violet-500",
      };
    }
    if (upper.includes("COMPRESS") || upper.includes("COMPILE") || upper === "MRC") {
      return {
        label: "Compress + Compile",
        badgeClass: "bg-indigo-50 text-indigo-700 ring-1 ring-indigo-200",
        dotClass: "bg-indigo-500",
      };
    }
    if (upper.includes("VERAPDF")) {
      return {
        label: "Check veraPDF",
        badgeClass: "bg-amber-50 text-amber-700 ring-1 ring-amber-200",
        dotClass: "bg-amber-500",
      };
    }
    if (upper.includes("UPLOAD")) {
      return {
        label: "UPLOAD",
        badgeClass: "bg-cyan-50 text-cyan-700 ring-1 ring-cyan-200",
        dotClass: "bg-cyan-500",
      };
    }

    return {
      label: raw,
      badgeClass: "bg-blue-50 text-blue-700 ring-1 ring-blue-200",
      dotClass: "bg-blue-500",
    };
  }

  return {
    label: status || "UNKNOWN",
    badgeClass: "glass-chip text-[#4d6280]",
    dotClass: null,
  };
}

