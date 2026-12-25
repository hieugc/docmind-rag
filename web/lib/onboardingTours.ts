import { driver, type DriveStep } from "driver.js";

export type TourSurface = "workspace" | "manage";

const STORAGE_KEYS: Record<TourSurface, string> = {
  workspace: "docmind.tour.workspace.v1",
  manage: "docmind.tour.manage.v1",
};

function isTargetVisible(selector: string): boolean {
  const el = document.querySelector<HTMLElement>(selector);
  if (!el) return false;
  const rect = el.getBoundingClientRect();
  return rect.width > 0 && rect.height > 0;
}

function buildSteps(surface: TourSurface): DriveStep[] {
  if (surface === "workspace") {
    const steps: DriveStep[] = [
      {
        element: '[data-tour="ws-notebook"]',
        popover: {
          title: "1. Choose or Create a Notebook",
          description:
            "Switch between isolated project notebooks or create a new notebook here before uploading documents.",
          side: "bottom",
          align: "start",
        },
      },
      {
        element: '[data-tour="ws-sources"]',
        popover: {
          title: "2. Select Sources & Upload PDFs",
          description:
            "Check or uncheck chapters, spreadsheet tabs, figures, or XML branches in the Knowledge Tree to scope retrieval. Drop PDFs or documents to run Layout-Decoupled Vision OCR + OpenAI embeddings.",
          side: "right",
          align: "start",
        },
      },
      {
        element: '[data-tour="ws-chat"]',
        popover: {
          title: "3. Multi-Turn Chat, Citations & Studio",
          description:
            "Ask grounded questions, inspect inline [1] citations in the Source Viewer, save answers to Notes, or switch to Briefing Doc, FAQ, Study Guide, Mindmap, and Audio Overview.",
          side: "left",
          align: "start",
        },
      },
      {
        element: '[data-tour="ws-manage"]',
        popover: {
          title: "4. Management Console & Settings",
          description:
            "Open Manage or Eval to debug OCR bounding boxes in OCR Inspector, hot-tune pipeline thresholds in Settings, manage Recruiter accounts, or run RAG benchmarks.",
          side: "bottom",
          align: "end",
        },
      },
    ];
    return steps.map((step) =>
      typeof step.element === "string" && !isTargetVisible(step.element)
        ? { popover: step.popover }
        : step,
    );
  }

  const manageSteps: DriveStep[] = [
    {
      element: '[data-tour="manage-tabs"]',
      popover: {
        title: "1. DocMind Management Console",
        description:
          "Navigate across Notebooks & OCR, OCR Inspector (2000px ONNX detection boxes & Re-OCR), Notes, Recruiter Accounts, Evaluation, and Runtime Settings.",
        side: "bottom",
        align: "start",
      },
    },
    {
      element: '[data-tour="manage-ocr-tab"]',
      popover: {
        title: "2. OCR Pipeline & Layout Inspector",
        description:
          "Trace Poppler rasterization, DocLayout-YOLO ONNX boxes, XY-Cut reading order, Vision batch retries, and chunk edits per page.",
        side: "bottom",
        align: "start",
      },
    },
    {
      element: '[data-tour="manage-settings-tab"]',
      popover: {
        title: "3. Hot-Tune Runtime Settings vs .env",
        description:
          "Override OCR render scale, layout confidence, review threshold, batch size, and inspector limits in PostgreSQL without restarting, or reset cleanly to .env defaults.",
        side: "bottom",
        align: "start",
      },
    },
  ];
  return manageSteps.map((step) =>
    typeof step.element === "string" && !isTargetVisible(step.element)
      ? { popover: step.popover }
      : step,
  );
}

export interface ActiveTourHandle {
  cleanup: () => void;
}

export function startDocMindTour(surface: TourSurface): ActiveTourHandle | null {
  if (typeof window === "undefined") return null;
  let unmounting = false;
  const instance = driver({
    showProgress: true,
    animate: true,
    allowClose: true,
    popoverClass: "docmind-tour-popover",
    nextBtnText: "Next",
    prevBtnText: "Previous",
    doneBtnText: "Done",
    steps: buildSteps(surface),
    onDestroyed: () => {
      if (!unmounting) {
        window.localStorage.setItem(STORAGE_KEYS[surface], "seen");
      }
    },
  });
  instance.drive();
  return {
    cleanup: () => {
      unmounting = true;
      instance.destroy();
    },
  };
}

export function shouldAutoStartTour(surface: TourSurface): boolean {
  if (typeof window === "undefined") return false;
  return window.localStorage.getItem(STORAGE_KEYS[surface]) !== "seen";
}
