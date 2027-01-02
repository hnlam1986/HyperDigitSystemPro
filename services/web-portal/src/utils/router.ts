export type ActiveModule = "ops" | "batches" | "indexing" | "qc" | "signing" | "packaging" | "admin";
export type OpsTab = "workers" | "jobs" | "dlq" | "checklist";

export interface PortalRoute {
  module: ActiveModule;
  opsTab: OpsTab;
  hosoCode: string | null;
  docId: string | null;
}

const VALID_OPS_TABS: ReadonlySet<string> = new Set(["workers", "jobs", "dlq", "checklist"]);

export function parsePortalRoute(pathname: string, search: string): PortalRoute {
  const cleanPath = pathname.replace(/\/+$/, "") || "/";
  const segments = cleanPath.split("/").filter(Boolean);
  const params = new URLSearchParams(search);
  const first = (segments[0] || "ops").toLowerCase();

  if (first === "batches") {
    return { module: "batches", opsTab: "workers", hosoCode: null, docId: null };
  }

  if (first === "indexing") {
    const hosoCode = segments[1] ? decodeURIComponent(segments[1]) : null;
    const docId = params.get("doc");
    return { module: "indexing", opsTab: "workers", hosoCode, docId };
  }

  if (first === "qc") {
    const docId = segments[1] ? decodeURIComponent(segments[1]) : null;
    return { module: "qc", opsTab: "workers", hosoCode: null, docId };
  }

  if (first === "signing") {
    return { module: "signing", opsTab: "workers", hosoCode: null, docId: null };
  }

  if (first === "packaging") {
    return { module: "packaging", opsTab: "workers", hosoCode: null, docId: null };
  }

  if (first === "admin") {
    return { module: "admin", opsTab: "workers", hosoCode: null, docId: null };
  }

  // Default: / or /ops or /ops/:tab
  const tabCandidate = (segments[1] || "workers").toLowerCase();
  const opsTab: OpsTab = VALID_OPS_TABS.has(tabCandidate) ? (tabCandidate as OpsTab) : "workers";
  return { module: "ops", opsTab, hosoCode: null, docId: null };
}

export function navigatePortal(url: string, replace = false): void {
  const current = `${window.location.pathname}${window.location.search}`;
  if (current === url) return;
  if (replace) {
    window.history.replaceState(null, "", url);
  } else {
    window.history.pushState(null, "", url);
  }
  window.dispatchEvent(new Event("portal:navigate"));
}

