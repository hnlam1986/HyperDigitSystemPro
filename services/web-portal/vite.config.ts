import { defineConfig } from "vite";
import react from "@vitejs/plugin-react";
import tailwindcss from "@tailwindcss/vite";

const mod03Target = process.env.VITE_MOD03_TARGET || "http://10.10.10.7:5030";
const coreApiTarget = process.env.VITE_CORE_API_TARGET || "http://10.10.10.7:5040";

export default defineConfig({
  plugins: [react(), tailwindcss()],
  server: {
    host: "0.0.0.0",
    port: 5173,
    proxy: {
      "^/api/v1/(ho-so|phong|van-ban|lookups|qc|signing|packaging|auth|admin)": {
        target: coreApiTarget,
        changeOrigin: true,
      },
      "/hubs/qc-events": {
        target: coreApiTarget,
        changeOrigin: true,
        ws: true,
      },
      "/api": {
        target: mod03Target,
        changeOrigin: true,
      },
      "/hubs": {
        target: mod03Target,
        changeOrigin: true,
        ws: true,
      },
      "/health": {
        target: mod03Target,
        changeOrigin: true,
      },
    },
  },
});
