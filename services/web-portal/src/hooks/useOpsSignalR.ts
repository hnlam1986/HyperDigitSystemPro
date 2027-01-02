import { useEffect, useState } from "react";
import * as signalR from "@microsoft/signalr";
import type { JobProgressEvent, LiveOpsEvent, PipelineSummaryResponse } from "../types/ops";

export type SignalRState = "CONNECTED" | "RECONNECTING" | "DISCONNECTED";

interface UseOpsSignalROptions {
  onStageMetrics: (payload: PipelineSummaryResponse) => void;
  onJobProgress: (evt: JobProgressEvent) => void;
  onJobUpdated: () => void;
  onEvent: (evt: LiveOpsEvent) => void;
}

export function useOpsSignalR({
  onStageMetrics,
  onJobProgress,
  onJobUpdated,
  onEvent,
}: UseOpsSignalROptions): SignalRState {
  const [state, setState] = useState<SignalRState>("DISCONNECTED");

  useEffect(() => {
    const hubBase = (import.meta.env.VITE_API_BASE_URL || "").replace(/\/+$/, "");
    const connection = new signalR.HubConnectionBuilder()
      .withUrl(`${hubBase}/hubs/digitization-ops`)
      .withAutomaticReconnect([0, 2000, 5000, 10000])
      .configureLogging(signalR.LogLevel.Warning)
      .build();

    connection.on("StageMetricsUpdated", (payload: PipelineSummaryResponse) => {
      onStageMetrics(payload);
    });

    connection.on("JobProgressUpdated", (evt: JobProgressEvent) => {
      onJobProgress(evt);
    });

    connection.on("JobResultUpdated", (evt: Record<string, unknown>) => {
      const status = String(evt.status ?? "UPDATED");
      const jobId = String(evt.job_id ?? "");
      const batchId = String(evt.batch_id ?? "");
      const errCode = evt.error_code ? ` [${evt.error_code}]` : "";
      onEvent({
        id: `${Date.now()}-${Math.random().toString(36).slice(2, 7)}`,
        timestamp: new Date().toISOString(),
        kind: "JOB",
        title: `Job ${jobId} → ${status}${errCode}`,
        detail: `Batch ${batchId} • Node ${String(evt.node_id ?? "-")}`,
        severity:
          status === "COMPLETED"
            ? "success"
            : status === "FAILED"
              ? "error"
              : "warn",
      });
      onJobUpdated();
    });

    connection.on(
      "WorkerControlEvent",
      (evt: { routing_key?: string; payload?: Record<string, unknown> }) => {
        const rk = evt.routing_key ?? "worker.control";
        const isAlert = rk.startsWith("worker.alert.");
        const nodeId = String(evt.payload?.node_id ?? "");
        const msg = String(
          evt.payload?.message ?? evt.payload?.status ?? JSON.stringify(evt.payload ?? {})
        );
        onEvent({
          id: `${Date.now()}-${Math.random().toString(36).slice(2, 7)}`,
          timestamp: new Date().toISOString(),
          kind: isAlert ? "ALERT" : "CONTROL",
          title: `${rk}${nodeId ? ` (${nodeId})` : ""}`,
          detail: msg,
          severity: isAlert ? "warn" : "info",
        });
      }
    );

    connection.onreconnecting(() => setState("RECONNECTING"));
    connection.onreconnected(() => setState("CONNECTED"));
    connection.onclose(() => setState("DISCONNECTED"));

    let disposed = false;
    connection
      .start()
      .then(() => {
        if (!disposed) {
          setState("CONNECTED");
          return connection.invoke("JoinOpsGroup").catch(() => undefined);
        }
      })
      .catch(() => {
        if (!disposed) setState("DISCONNECTED");
      });

    return () => {
      disposed = true;
      void connection.stop();
    };
  }, [onStageMetrics, onJobProgress, onJobUpdated, onEvent]);

  return state;
}

