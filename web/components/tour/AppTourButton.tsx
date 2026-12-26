"use client";

import { useEffect, useRef } from "react";
import { HelpCircle } from "lucide-react";
import { shouldAutoStartTour, startDocMindTour, type TourSurface } from "@/lib/onboardingTours";

interface AppTourButtonProps {
  surface: TourSurface;
  className?: string;
}

export function AppTourButton({ surface, className = "ws-button" }: AppTourButtonProps) {
  const activeTour = useRef<ReturnType<typeof startDocMindTour>>(null);

  useEffect(() => {
    if (!shouldAutoStartTour(surface)) return;
    const frame = window.requestAnimationFrame(() => {
      activeTour.current = startDocMindTour(surface);
    });
    return () => {
      window.cancelAnimationFrame(frame);
      activeTour.current?.cleanup();
      activeTour.current = null;
    };
  }, [surface]);

  function replayTour() {
    activeTour.current?.cleanup();
    activeTour.current = startDocMindTour(surface);
  }

  return (
    <button
      type="button"
      onClick={replayTour}
      className={className}
      aria-label="Open interactive guide"
      title="Interactive UI guide"
    >
      <HelpCircle size={13} className="text-tone-indigo" />
      Guide
    </button>
  );
}
