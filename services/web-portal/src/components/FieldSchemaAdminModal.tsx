import { useMemo, useState } from "react";
import {
  ArrowDown,
  ArrowUp,
  Check,
  Eye,
  EyeOff,
  GripVertical,
  Pencil,
  Plus,
  SlidersHorizontal,
  Trash2,
  X,
} from "lucide-react";
import { IndexingApiError, indexingApi } from "../api/indexingApi";
import type {
  MetadataFieldDefinition,
  MetadataFieldType,
  MetadataLevel,
} from "../types/indexing";
import { GlassSelect } from "./GlassSelect";
import { SlidingPillTabs } from "./SlidingPillTabs";

interface FieldSchemaAdminModalProps {
  fields: MetadataFieldDefinition[];
  actorId: string;
  onClose: () => void;
  onChanged: (nextFields: MetadataFieldDefinition[]) => void;
}

const LEVEL_TABS: Array<{ key: MetadataLevel; label: string }> = [
  { key: "vanban", label: "Cấp 3: Văn bản" },
  { key: "hoso", label: "Cấp 2: Hồ sơ" },
  { key: "phong", label: "Cấp 1: Phông" },
];

export function FieldSchemaAdminModal({
  fields,
  actorId,
  onClose,
  onChanged,
}: FieldSchemaAdminModalProps) {
  const [level, setLevel] = useState<MetadataLevel>("vanban");
  const [busyKey, setBusyKey] = useState<string | null>(null);
  const [draggedKey, setDraggedKey] = useState<string | null>(null);
  const [dragOverKey, setDragOverKey] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);

  // Add custom field form
  const [newKey, setNewKey] = useState("");
  const [newLabel, setNewLabel] = useState("");
  const [newType, setNewType] = useState<MetadataFieldType>("text");
  const [newColSpan, setNewColSpan] = useState<1 | 2>(1);
  const [newPlaceholder, setNewPlaceholder] = useState("");
  const [newRequired, setNewRequired] = useState(false);

  // Inline edit state
  const [editingKey, setEditingKey] = useState<string | null>(null);
  const [editLabel, setEditLabel] = useState("");
  const [editType, setEditType] = useState<MetadataFieldType>("text");
  const [editColSpan, setEditColSpan] = useState<1 | 2>(1);
  const [editSortOrder, setEditSortOrder] = useState(100);
  const [editPlaceholder, setEditPlaceholder] = useState("");
  const [editRequired, setEditRequired] = useState(false);

  const levelFields = useMemo(
    () =>
      fields
        .filter((f) => f.level === level)
        .sort((a, b) => a.sortOrder - b.sortOrder || a.fieldKey.localeCompare(b.fieldKey)),
    [fields, level]
  );

  const reloadAll = async () => {
    const latest = await indexingApi.listFieldSchemas();
    onChanged(latest);
  };

  const applyReorder = async (nextOrdered: MetadataFieldDefinition[]) => {
    setBusyKey("__reorder__");
    setError(null);
    try {
      const updates: Promise<MetadataFieldDefinition>[] = [];
      nextOrdered.forEach((f, idx) => {
        const nextSort = (idx + 1) * 10;
        if (f.sortOrder !== nextSort) {
          updates.push(
            indexingApi.updateFieldSchema(
              f.level,
              f.fieldKey,
              {
                level: f.level,
                fieldKey: f.fieldKey,
                label: f.label,
                fieldType: f.fieldType,
                datalistCat: f.datalistCat,
                placeholder: f.placeholder,
                isRequired: f.isRequired,
                isVisible: f.isVisible,
                colSpan: f.colSpan,
                sortOrder: nextSort,
              },
              actorId
            )
          );
        }
      });
      if (updates.length > 0) {
        await Promise.all(updates);
        await reloadAll();
        setNotice("Đã lưu thứ tự vị trí mới — form Biên mục đã tự động sắp xếp lại.");
      }
    } catch (err) {
      setError(err instanceof IndexingApiError ? err.message : String(err));
    } finally {
      setBusyKey(null);
    }
  };

  const handleMove = async (idx: number, delta: -1 | 1) => {
    const targetIdx = idx + delta;
    if (targetIdx < 0 || targetIdx >= levelFields.length) return;
    const copy = [...levelFields];
    const [moved] = copy.splice(idx, 1);
    copy.splice(targetIdx, 0, moved);
    await applyReorder(copy);
  };

  const handleDropOn = async (targetKey: string) => {
    if (!draggedKey || draggedKey === targetKey) {
      setDraggedKey(null);
      setDragOverKey(null);
      return;
    }
    const fromIdx = levelFields.findIndex((f) => f.fieldKey === draggedKey);
    const toIdx = levelFields.findIndex((f) => f.fieldKey === targetKey);
    setDraggedKey(null);
    setDragOverKey(null);
    if (fromIdx < 0 || toIdx < 0) return;
    const copy = [...levelFields];
    const [moved] = copy.splice(fromIdx, 1);
    copy.splice(toIdx, 0, moved);
    await applyReorder(copy);
  };

  const handleToggleVisible = async (f: MetadataFieldDefinition) => {
    setBusyKey(f.fieldKey);
    setError(null);
    try {
      await indexingApi.updateFieldSchema(
        f.level,
        f.fieldKey,
        {
          level: f.level,
          fieldKey: f.fieldKey,
          label: f.label,
          fieldType: f.fieldType,
          datalistCat: f.datalistCat,
          placeholder: f.placeholder,
          isRequired: f.isRequired,
          isVisible: !f.isVisible,
          colSpan: f.colSpan,
          sortOrder: f.sortOrder,
        },
        actorId
      );
      await reloadAll();
    } catch (err) {
      setError(err instanceof IndexingApiError ? err.message : String(err));
    } finally {
      setBusyKey(null);
    }
  };

  const startEdit = (f: MetadataFieldDefinition) => {
    setEditingKey(f.fieldKey);
    setEditLabel(f.label);
    setEditType(f.fieldType);
    setEditColSpan(f.colSpan === 2 ? 2 : 1);
    setEditSortOrder(f.sortOrder);
    setEditPlaceholder(f.placeholder || "");
    setEditRequired(f.isRequired);
    setError(null);
  };

  const handleSaveEdit = async (f: MetadataFieldDefinition) => {
    setBusyKey(f.fieldKey);
    setError(null);
    try {
      await indexingApi.updateFieldSchema(
        f.level,
        f.fieldKey,
        {
          level: f.level,
          fieldKey: f.fieldKey,
          label: editLabel.trim(),
          fieldType:
            !f.isSystem || f.fieldType === "text" || f.fieldType === "textarea"
              ? editType
              : f.fieldType,
          datalistCat: f.datalistCat,
          placeholder: editPlaceholder.trim() || null,
          isRequired: f.fieldType === "readonly" ? f.isRequired : editRequired,
          isVisible: f.isVisible,
          colSpan: editColSpan,
          sortOrder: Number(editSortOrder) || f.sortOrder,
        },
        actorId
      );
      setEditingKey(null);
      setNotice(`Đã cập nhật trường "${editLabel.trim()}".`);
      await reloadAll();
    } catch (err) {
      setError(err instanceof IndexingApiError ? err.message : String(err));
    } finally {
      setBusyKey(null);
    }
  };

  const handleCreate = async (e: React.FormEvent) => {
    e.preventDefault();
    setBusyKey("__create__");
    setError(null);
    setNotice(null);
    try {
      const nextSort =
        levelFields.length > 0 ? Math.max(...levelFields.map((x) => x.sortOrder)) + 10 : 220;
      await indexingApi.createCustomField(
        {
          level,
          fieldKey: newKey.trim(),
          label: newLabel.trim(),
          fieldType: newType,
          datalistCat: null,
          placeholder: newPlaceholder.trim() || null,
          isRequired: newRequired,
          isVisible: true,
          colSpan: newColSpan,
          sortOrder: nextSort,
        },
        actorId
      );
      setNewKey("");
      setNewLabel("");
      setNewPlaceholder("");
      setNewRequired(false);
      setNewType("text");
      setNewColSpan(1);
      setNotice("Đã thêm trường tùy chỉnh mới (lưu tự động vào dynamic_fields JSONB).");
      await reloadAll();
    } catch (err) {
      setError(err instanceof IndexingApiError ? err.message : String(err));
    } finally {
      setBusyKey(null);
    }
  };

  const handleDelete = async (f: MetadataFieldDefinition) => {
    if (f.isSystem) return;
    if (!window.confirm(`Xóa trường tùy chỉnh "${f.label}" (${f.fieldKey}) khỏi cấu hình?`)) {
      return;
    }
    setBusyKey(f.fieldKey);
    setError(null);
    try {
      await indexingApi.deleteCustomField(f.level, f.fieldKey, actorId);
      setNotice(`Đã xóa trường "${f.label}".`);
      await reloadAll();
    } catch (err) {
      setError(err instanceof IndexingApiError ? err.message : String(err));
    } finally {
      setBusyKey(null);
    }
  };

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-[#12233f]/35 p-4 backdrop-blur-sm">
      <div className="app-canvas flex max-h-[90vh] w-full max-w-4xl flex-col overflow-hidden rounded-2xl border border-white/90 shadow-[0_28px_70px_-14px_rgba(18,38,76,0.34)]">
        {/* Header */}
        <div className="flex items-center justify-between border-b border-[#d4e2f3] bg-white/80 px-5 py-3.5 backdrop-blur-xl">
          <div className="flex items-center gap-2.5">
            <SlidersHorizontal className="h-4 w-4 text-[#2b5fd4]" />
            <h2 className="text-sm font-bold text-[#13223b]">
              Quản trị trường Biên mục (Admin — Ẩn/Hiện & Trường tùy chỉnh)
            </h2>
          </div>
          <button
            type="button"
            onClick={onClose}
            className="btn-glass rounded-xl p-1.5 transition"
          >
            <X className="h-4 w-4" />
          </button>
        </div>

        {/* Level Tabs — sliding glass pill tabs */}
        <div className="flex items-center border-b border-[#d4e2f3] bg-white/60 px-5 py-2.5 backdrop-blur-md">
          <SlidingPillTabs
            activeKey={level}
            onChange={(key) => {
              setLevel(key);
              setEditingKey(null);
              setError(null);
            }}
            items={LEVEL_TABS.map((t) => {
              const total = fields.filter((f) => f.level === t.key).length;
              const visible = fields.filter((f) => f.level === t.key && f.isVisible).length;
              return { key: t.key, label: `${t.label} (${visible}/${total})` };
            })}
          />
        </div>

        {/* Alerts */}
        {error && (
          <div className="border-b border-rose-200 bg-rose-50/95 px-5 py-2 text-xs text-rose-800">
            {error}
          </div>
        )}
        {notice && (
          <div className="border-b border-emerald-200 bg-emerald-50/95 px-5 py-2 text-xs text-emerald-800">
            {notice}
          </div>
        )}

        {/* Body */}
        <div className="min-h-0 flex-1 space-y-4 overflow-y-auto p-5 text-xs">
          {/* Add custom field form */}
          <form
            onSubmit={(e) => void handleCreate(e)}
            className="glass-surface rounded-2xl p-4"
          >
            <div className="mb-2.5 flex items-center gap-1.5 font-bold text-[#2b5fd4]">
              <Plus className="h-3.5 w-3.5" /> Thêm trường mới do người dùng tạo (cấp{" "}
              {level === "vanban" ? "Văn bản" : level === "hoso" ? "Hồ sơ" : "Phông"})
            </div>
            <div className="grid grid-cols-12 gap-2">
              <input
                required
                value={newKey}
                onChange={(e) => setNewKey(e.target.value)}
                placeholder="Mã trường (VD: ma_du_an)"
                className="glass-subcard col-span-3 rounded-xl px-2.5 py-1.5 font-mono text-[#13223b] focus:border-[#376fe4] focus:bg-white focus:outline-none"
              />
              <input
                required
                value={newLabel}
                onChange={(e) => setNewLabel(e.target.value)}
                placeholder="Nhãn hiển thị (VD: Mã dự án)"
                className="glass-subcard col-span-3 rounded-xl px-2.5 py-1.5 text-[#13223b] focus:border-[#376fe4] focus:bg-white focus:outline-none"
              />
              <GlassSelect
                value={newType}
                onChange={(v) => setNewType(v as MetadataFieldType)}
                className="col-span-2 w-full"
                options={[
                  { value: "text", label: "Textbox (1 dòng)" },
                  { value: "textarea", label: "Textarea (nhiều dòng)" },
                  { value: "number", label: "Số (number)" },
                  { value: "date", label: "Ngày (date)" },
                ]}
              />
              <GlassSelect
                value={String(newColSpan)}
                onChange={(v) => setNewColSpan(Number(v) === 2 ? 2 : 1)}
                className="col-span-2 w-full"
                options={[
                  { value: "1", label: "Nửa hàng (1 cột)" },
                  { value: "2", label: "Toàn hàng (2 cột)" },
                ]}
              />
              <button
                type="submit"
                disabled={busyKey === "__create__"}
                className="btn-brand-active col-span-2 inline-flex items-center justify-center gap-1 rounded-xl px-3 py-1.5 font-semibold transition disabled:opacity-50"
              >
                <Plus className="h-3.5 w-3.5" /> Thêm
              </button>
              <input
                value={newPlaceholder}
                onChange={(e) => setNewPlaceholder(e.target.value)}
                placeholder="Gợi ý nhập (placeholder — tùy chọn)"
                className="glass-subcard col-span-9 rounded-xl px-2.5 py-1.5 text-[#13223b] focus:border-[#376fe4] focus:bg-white focus:outline-none"
              />
              <label className="col-span-3 flex items-center gap-2 font-medium text-[#3f5370]">
                <input
                  type="checkbox"
                  checked={newRequired}
                  onChange={(e) => setNewRequired(e.target.checked)}
                  className="accent-[#2f66df]"
                />
                Bắt buộc nhập
              </label>
            </div>
          </form>

          {/* Existing fields table */}
          <div className="glass-surface overflow-hidden rounded-2xl">
            <table className="w-full text-left">
              <thead className="border-b border-[#d6e3f2] bg-white/60 text-[11px] text-[#5a6f8c]">
                <tr>
                  <th className="px-3 py-2">Vị trí (Kéo / ↑↓)</th>
                  <th className="px-3 py-2">Hiển thị</th>
                  <th className="px-3 py-2">Mã trường & Nhãn</th>
                  <th className="px-3 py-2">Kiểu / Độ rộng</th>
                  <th className="px-3 py-2">Nguồn</th>
                  <th className="px-3 py-2 text-right">Thao tác</th>
                </tr>
              </thead>
              <tbody className="divide-y divide-slate-100">
                {levelFields.map((f, idx) => {
                  const isEditing = editingKey === f.fieldKey;
                  const isDragOver = dragOverKey === f.fieldKey && draggedKey !== f.fieldKey;
                  return (
                    <tr
                      key={f.fieldKey}
                      draggable={!isEditing && busyKey !== "__reorder__"}
                      onDragStart={() => setDraggedKey(f.fieldKey)}
                      onDragOver={(e) => {
                        e.preventDefault();
                        if (dragOverKey !== f.fieldKey) setDragOverKey(f.fieldKey);
                      }}
                      onDragLeave={() => {
                        if (dragOverKey === f.fieldKey) setDragOverKey(null);
                      }}
                      onDrop={(e) => {
                        e.preventDefault();
                        void handleDropOn(f.fieldKey);
                      }}
                      onDragEnd={() => {
                        setDraggedKey(null);
                        setDragOverKey(null);
                      }}
                      className={`${
                        f.isVisible ? "hover:bg-slate-50" : "bg-slate-50/80 opacity-60"
                      } ${isDragOver ? "border-t-2 border-blue-500 bg-blue-50/50" : ""} ${
                        draggedKey === f.fieldKey ? "opacity-40" : ""
                      }`}
                    >
                      <td className="px-3 py-2">
                        {isEditing ? (
                          <input
                            type="number"
                            value={editSortOrder}
                            onChange={(e) => setEditSortOrder(Number(e.target.value))}
                            className="w-16 rounded border border-slate-300/90 bg-slate-50 px-1.5 py-1 font-mono text-slate-900"
                          />
                        ) : (
                          <div className="flex items-center gap-1">
                            <span
                              title="Kéo thả để đổi vị trí"
                              className="cursor-grab text-slate-400 hover:text-slate-700 active:cursor-grabbing"
                            >
                              <GripVertical className="h-4 w-4" />
                            </span>
                            <button
                              type="button"
                              disabled={idx === 0 || busyKey !== null}
                              onClick={() => void handleMove(idx, -1)}
                              title="Đưa lên trên"
                              className="rounded border border-slate-200 bg-white p-0.5 text-slate-500 hover:bg-slate-100 hover:text-slate-900 disabled:opacity-30"
                            >
                              <ArrowUp className="h-3 w-3" />
                            </button>
                            <button
                              type="button"
                              disabled={idx === levelFields.length - 1 || busyKey !== null}
                              onClick={() => void handleMove(idx, 1)}
                              title="Đưa xuống dưới"
                              className="rounded border border-slate-200 bg-white p-0.5 text-slate-500 hover:bg-slate-100 hover:text-slate-900 disabled:opacity-30"
                            >
                              <ArrowDown className="h-3 w-3" />
                            </button>
                            <span className="ml-1 font-mono text-[11px] text-slate-400">
                              #{idx + 1}
                            </span>
                          </div>
                        )}
                      </td>
                      <td className="px-3 py-2">
                        <button
                          type="button"
                          disabled={busyKey === f.fieldKey}
                          onClick={() => void handleToggleVisible(f)}
                          title={f.isVisible ? "Đang hiện — bấm để ẩn" : "Đang ẩn — bấm để hiện"}
                          className={`inline-flex items-center gap-1 rounded px-2 py-1 text-[11px] font-medium ${
                            f.isVisible
                              ? "bg-emerald-50 text-emerald-700 hover:bg-emerald-500/25"
                              : "bg-slate-100 text-slate-500 hover:bg-slate-200"
                          }`}
                        >
                          {f.isVisible ? <Eye className="h-3.5 w-3.5" /> : <EyeOff className="h-3.5 w-3.5" />}
                          {f.isVisible ? "Hiện" : "Ẩn"}
                        </button>
                      </td>
                      <td className="px-3 py-2">
                        {isEditing ? (
                          <div className="space-y-1">
                            <input
                              value={editLabel}
                              onChange={(e) => setEditLabel(e.target.value)}
                              className="w-full rounded border border-slate-300/90 bg-slate-50 px-2 py-1 text-slate-900"
                            />
                            <input
                              value={editPlaceholder}
                              onChange={(e) => setEditPlaceholder(e.target.value)}
                              placeholder="Placeholder..."
                              className="w-full rounded border border-slate-300/90 bg-slate-50 px-2 py-1 text-[11px] text-slate-700"
                            />
                          </div>
                        ) : (
                          <div>
                            <div className="font-medium text-slate-900">
                              {f.label}
                              {f.isRequired && <span className="ml-1 text-rose-400">*</span>}
                            </div>
                            <div className="font-mono text-[10px] text-slate-500">{f.fieldKey}</div>
                          </div>
                        )}
                      </td>
                      <td className="px-3 py-2">
                        {isEditing ? (
                          <div className="flex flex-col gap-1">
                            {(!f.isSystem || f.fieldType === "text" || f.fieldType === "textarea") && (
                              <GlassSelect
                                size="xs"
                                value={editType}
                                onChange={(v) => setEditType(v as MetadataFieldType)}
                                className="w-full rounded-lg"
                                options={
                                  f.isSystem
                                    ? [
                                        { value: "text", label: "Textbox (1 dòng)" },
                                        { value: "textarea", label: "Textarea (nhiều dòng)" },
                                      ]
                                    : [
                                        { value: "text", label: "Textbox (1 dòng)" },
                                        { value: "textarea", label: "Textarea (nhiều dòng)" },
                                        { value: "number", label: "Số (number)" },
                                        { value: "date", label: "Ngày (date)" },
                                      ]
                                }
                              />
                            )}
                            <GlassSelect
                              size="xs"
                              value={String(editColSpan)}
                              onChange={(v) => setEditColSpan(Number(v) === 2 ? 2 : 1)}
                              className="w-full rounded-lg"
                              options={[
                                { value: "1", label: "1 cột" },
                                { value: "2", label: "2 cột" },
                              ]}
                            />
                            {f.fieldType !== "readonly" && (
                              <label className="mt-0.5 flex cursor-pointer items-center gap-1.5 text-[11px] text-slate-700">
                                <input
                                  type="checkbox"
                                  checked={editRequired}
                                  onChange={(e) => setEditRequired(e.target.checked)}
                                  className="accent-rose-500"
                                />
                                Bắt buộc nhập
                              </label>
                            )}
                          </div>
                        ) : (
                          <span className="whitespace-nowrap font-mono text-[11px] text-slate-700">
                            {f.fieldType === "text" ? "textbox" : f.fieldType} • {f.colSpan} cột
                          </span>
                        )}
                      </td>
                      <td className="px-3 py-2">
                        {f.isSystem ? (
                          <span className="inline-block whitespace-nowrap rounded-full bg-indigo-50 px-2 py-0.5 text-[10px] font-semibold text-indigo-700">
                            Chuẩn TT05
                          </span>
                        ) : (
                          <span className="inline-block whitespace-nowrap rounded-full bg-amber-50 px-2 py-0.5 text-[10px] font-semibold text-amber-700">
                            Tùy chỉnh
                          </span>
                        )}
                      </td>
                      <td className="px-3 py-2 text-right">
                        {isEditing ? (
                          <div className="inline-flex gap-1">
                            <button
                              type="button"
                              disabled={busyKey === f.fieldKey}
                              onClick={() => void handleSaveEdit(f)}
                              className="inline-flex items-center gap-1 rounded bg-emerald-600 px-2 py-1 text-[11px] text-white hover:bg-emerald-500"
                            >
                              <Check className="h-3 w-3" /> Lưu
                            </button>
                            <button
                              type="button"
                              onClick={() => setEditingKey(null)}
                              className="rounded bg-slate-100 px-2 py-1 text-[11px] text-slate-700 hover:bg-slate-200"
                            >
                              Hủy
                            </button>
                          </div>
                        ) : (
                          <div className="inline-flex gap-1">
                            <button
                              type="button"
                              onClick={() => startEdit(f)}
                              title="Sửa nhãn / thứ tự / độ rộng"
                              className="rounded border border-slate-300/90 bg-white p-1.5 text-slate-700 hover:bg-slate-100"
                            >
                              <Pencil className="h-3 w-3" />
                            </button>
                            {!f.isSystem && (
                              <button
                                type="button"
                                disabled={busyKey === f.fieldKey}
                                onClick={() => void handleDelete(f)}
                                title="Xóa trường tùy chỉnh"
                                className="rounded border border-rose-200 bg-rose-50 p-1.5 text-rose-700 hover:bg-rose-500/20"
                              >
                                <Trash2 className="h-3 w-3" />
                              </button>
                            )}
                          </div>
                        )}
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        </div>
      </div>
    </div>
  );
}

