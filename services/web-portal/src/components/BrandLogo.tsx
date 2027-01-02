import { useId } from "react";

interface BrandLogoProps {
  size?: "sm" | "md" | "lg";
  className?: string;
}

/**
 * Application brand logo matching the design mockup:
 * Luminous frosted-white glass tile with a sleek cyan -> sky-blue -> indigo waveform pulse.
 */
export function BrandLogo({ size = "md", className = "" }: BrandLogoProps) {
  const uid = useId().replace(/:/g, "");
  const gradId = `hdsp-pulse-grad-${uid}`;
  const glowId = `hdsp-pulse-glow-${uid}`;

  const dims =
    size === "sm"
      ? { box: "h-9 w-9 rounded-xl", svg: "h-6 w-6" }
      : size === "lg"
        ? { box: "h-12 w-12 rounded-2xl", svg: "h-8 w-8" }
        : { box: "h-10 w-10 rounded-xl", svg: "h-7 w-7" };

  return (
    <div
      className={`relative flex shrink-0 items-center justify-center border border-white/95 bg-gradient-to-br from-white/95 via-[#f7faff]/90 to-[#ebf3fd]/85 shadow-[0_6px_16px_-4px_rgba(59,130,246,0.22),inset_0_1px_1px_rgba(255,255,255,0.95)] ring-1 ring-[#cddff5]/75 ${dims.box} ${className}`}
      aria-hidden="true"
    >
      <svg
        viewBox="0 0 36 36"
        fill="none"
        xmlns="http://www.w3.org/2000/svg"
        className={dims.svg}
      >
        <defs>
          <linearGradient id={gradId} x1="4" y1="18" x2="32" y2="18" gradientUnits="userSpaceOnUse">
            <stop offset="0%" stopColor="#26c6da" />
            <stop offset="32%" stopColor="#35a7e8" />
            <stop offset="56%" stopColor="#4278e8" />
            <stop offset="82%" stopColor="#6560dd" />
            <stop offset="100%" stopColor="#7357d8" />
          </linearGradient>
          <filter id={glowId} x="-20%" y="-20%" width="140%" height="140%">
            <feDropShadow dx="0" dy="1.5" stdDeviation="1.4" floodColor="#4f7be8" floodOpacity="0.28" />
          </filter>
        </defs>
        <path
          d="M 5.5 18.5 H 11.4 L 15.6 7.8 L 20.5 27.6 L 24.8 18.5 H 30.5"
          stroke={`url(#${gradId})`}
          strokeWidth="3.2"
          strokeLinecap="round"
          strokeLinejoin="round"
          filter={`url(#${glowId})`}
        />
      </svg>
    </div>
  );
}

