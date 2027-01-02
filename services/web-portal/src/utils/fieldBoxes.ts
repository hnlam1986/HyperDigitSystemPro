import type { OcrFieldBox } from "../types/indexing";

export const FIELD_BOXES_DYNAMIC_KEY = "__field_boxes__";

export type SavedFieldBoxesMap = Record<string, OcrFieldBox[]>;

export function parseSavedFieldBoxes(
  dynamicFields?: Record<string, string | null> | null
): SavedFieldBoxesMap {
  const raw = dynamicFields?.[FIELD_BOXES_DYNAMIC_KEY];
  if (!raw) return {};
  try {
    const parsed = JSON.parse(raw);
    if (parsed && typeof parsed === "object" && !Array.isArray(parsed)) {
      return parsed as SavedFieldBoxesMap;
    }
  } catch {
    // Ignore malformed JSON
  }
  return {};
}

export function serializeSavedFieldBoxes(map: SavedFieldBoxesMap): string {
  return JSON.stringify(map);
}

/** Merge auto-extracted OCR field_boxes with user-selected boxes (user selections override per field_key). */
export function mergeFieldBoxes(
  autoBoxes: OcrFieldBox[] | undefined,
  customMap: SavedFieldBoxesMap | undefined
): OcrFieldBox[] {
  const customKeys = new Set(Object.keys(customMap || {}));
  const merged: OcrFieldBox[] = (autoBoxes || []).filter((b) => !customKeys.has(b.field_key));
  if (customMap) {
    for (const boxes of Object.values(customMap)) {
      if (Array.isArray(boxes)) {
        merged.push(...boxes);
      }
    }
  }
  return merged;
}

