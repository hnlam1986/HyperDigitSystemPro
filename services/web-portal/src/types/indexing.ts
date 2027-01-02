export interface LockInfo {
  hosoCode: string;
  lockedBy: string;
  acquiredAt: string;
  expiresAt: string;
}

export interface HoSoQueueItem {
  hosoCode: string;
  phongCode: string;
  tieuDeHoSo: string | null;
  totalDocs: number;
  indexedDocs?: number;
  pendingQcDocs: number;
  lowConfidenceDocs: number;
  workflowState: string;
  activeLock: LockInfo | null;
  updatedAt: string;
}

export interface PhongMetadata {
  phongCode: string;
  tenPhong: string | null;
  coQuanLuuTru: string | null;
  maCoQuanLuuTru: string | null;
  lichSuDonVi: string | null;
  thoiGianTaiLieu: string | null;
  tongSoHoSo: number | null;
  tongSoVanBan: number | null;
  soMetGia: number | null;
  ngonNguChinh: string | null;
  congCuTraCuu: string | null;
  tinhTrangVatLy: string | null;
  ghiChu: string | null;
  dynamicFields: Record<string, string | null>;
  rowVersion: number;
  updatedAt: string;
}

export interface HoSoMetadata {
  hosoCode: string;
  phongCode: string;
  mucLucSo: string | null;
  hopSo: string | null;
  hoSoSo: string | null;
  tieuDeHoSo: string | null;
  thoiGianBatDau: string | null;
  thoiGianKetThuc: string | null;
  thoiHanBaoQuan: string | null;
  cheDoSuDung: string | null;
  ngonNgu: string | null;
  soLuongTo: number | null;
  soLuongVanBan: number | null;
  kyHieuThongTin: string | null;
  tuKhoa: string | null;
  tinhTrangVatLy: string | null;
  nguoiLapHoSo: string | null;
  ghiChu: string | null;
  dynamicFields: Record<string, string | null>;
  workflowState: string;
  rowVersion: number;
  updatedAt: string;
}

export interface VanBanMetadata {
  documentId: string;
  docCode: string;
  hosoCode: string;
  phongCode: string;
  jobId: string;
  seqNo: number;
  pageStart: number;
  pageEnd: number;
  soTo: number;
  loaiVanBan: string | null;
  soKyHieu: string | null;
  ngayBanHanh: string | null;
  coQuanBanHanh: string | null;
  trichYeu: string | null;
  ngonNgu: string | null;
  soTrang: string | null;
  doMat: string | null;
  doKhan: string | null;
  mucDoTinCay: string | null;
  nguoiKy: string | null;
  chucVuNguoiKy: string | null;
  noiNhan: string | null;
  tuKhoa: string | null;
  tinhTrangVatLy: string | null;
  butTich: string | null;
  ghiChu: string | null;
  dynamicFields: Record<string, string | null>;
  pdfaObjectKey: string;
  ocrJsonKey: string;
  pdfaValid: boolean;
  splitConfidence: number;
  lowConfidenceFlag: boolean;
  rescanReviewRequired?: boolean;
  rescanReviewNote?: string | null;
  workflowState: string;
  rowVersion: number;
  updatedAt: string;
}

export interface LookupCatalogItem {
  category: string;
  code: string;
  label: string;
  sortOrder: number;
}

export type MetadataLevel = "phong" | "hoso" | "vanban";
export type MetadataFieldType = "text" | "textarea" | "number" | "date" | "readonly";

export interface MetadataFieldDefinition {
  level: MetadataLevel;
  fieldKey: string;
  label: string;
  fieldType: MetadataFieldType;
  datalistCat: string | null;
  placeholder: string | null;
  isSystem: boolean;
  isRequired: boolean;
  isVisible: boolean;
  colSpan: number;
  sortOrder: number;
}

export interface UpsertFieldDefinitionRequest {
  level: MetadataLevel;
  fieldKey: string;
  label: string;
  fieldType: MetadataFieldType;
  datalistCat?: string | null;
  placeholder?: string | null;
  isRequired: boolean;
  isVisible: boolean;
  colSpan: number;
  sortOrder: number;
}

export interface HoSoWorkspaceResponse {
  phong: PhongMetadata;
  hoSo: HoSoMetadata;
  vanBans: VanBanMetadata[];
  activeLock: LockInfo | null;
  lookups: Record<string, LookupCatalogItem[]>;
  fieldSchemas?: MetadataFieldDefinition[];
}

export interface OcrFieldBox {
  field_key: string;
  page: number;
  bbox_norm: [number, number, number, number];
  text: string;
  confidence: number;
}

export interface OcrLineItem {
  text: string;
  bbox_norm: [number, number, number, number];
  confidence: number;
  language: string;
}

export interface OcrPageDetail {
  page_no: number;
  doc_page_index: number;
  width_px: number;
  height_px: number;
  dpi: number;
  language: string;
  lines: OcrLineItem[];
}

export interface OcrDocumentDetail {
  job_id: string;
  document_id: string;
  doc_seq: string;
  page_range: [number, number];
  split_confidence: number;
  low_confidence_flag: boolean;
  languages_detected: string[];
  full_text_utf8: string;
  suggested_fields: Record<string, string | null>;
  field_boxes: OcrFieldBox[];
  pages: OcrPageDetail[];
}

export interface QcQueueItem {
  documentid?: string;
  documentId?: string;
  doccode?: string;
  docCode?: string;
  hosocode?: string;
  hosoCode?: string;
  phongcode?: string;
  phongCode?: string;
  loaivanban?: string | null;
  loaiVanBan?: string | null;
  sokyhieu?: string | null;
  soKyHieu?: string | null;
  ngaybanhanh?: string | null;
  ngayBanHanh?: string | null;
  coquanbanhanh?: string | null;
  coQuanBanHanh?: string | null;
  trichyeu?: string | null;
  trichYeu?: string | null;
  workflowstate?: string;
  workflowState?: string;
  assignedtouserid?: string | null;
  assignedToUserId?: string | null;
  snapshothash?: string | null;
  snapshotHash?: string | null;
  openissuecount?: number;
  openIssueCount?: number;
  updatedat?: string;
  updatedAt?: string;
}

export interface QcFieldIssue {
  issueId: number;
  documentId: string;
  fieldKey: string;
  status: "PASSED" | "FAILED" | string;
  comment: string | null;
  reviewerId: string;
  resolved: boolean;
  createdAt: string;
}

export interface AuditLogEntry {
  auditId: number;
  entityType: string;
  entityId: string;
  action: string;
  actorId: string;
  actorIp: string | null;
  newValues: string | null;
  createdAt: string;
}

export interface QcDetailResponse {
  document: VanBanMetadata;
  assigned_to_user_id: string | null;
  snapshot_hash: string | null;
  qc_reviewed_by: string | null;
  qc_reviewed_at: string | null;
  issues: QcFieldIssue[];
  audit_logs: AuditLogEntry[];
}

