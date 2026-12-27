export type ExportFormat = 'Csv' | 'Xlsx';
export type ExportJobStatus = 'Pending' | 'Processing' | 'Completed' | 'Failed' | 'Cancelled';
export type OrderStatus = 'Pending' | 'Paid' | 'Shipped' | 'Delivered' | 'Cancelled';
export type OrderRegion = 'North' | 'South' | 'East' | 'West';

export interface ExportFilters {
  fromDate?: string | null;
  toDate?: string | null;
  status?: OrderStatus | null;
  region?: OrderRegion | null;
  simulateFailure: boolean;
}

export interface CreateExportRequest {
  format: ExportFormat;
  fromDate?: string | null;
  toDate?: string | null;
  status?: OrderStatus | null;
  region?: OrderRegion | null;
  simulateFailure: boolean;
}

export interface ExportJob {
  id: string;
  format: ExportFormat;
  filters: ExportFilters;
  status: ExportJobStatus;
  totalRows: number;
  processedRows: number;
  progressPercent: number;
  attemptCount: number;
  maxAttempts: number;
  filePath?: string | null;
  errorMessage?: string | null;
  createdAt: string;
  startedAt?: string | null;
  completedAt?: string | null;
}

export interface ExportSummary {
  total: number;
  active: number;
  completed: number;
  failed: number;
  cancelled: number;
}

export interface ExportJobListResponse {
  items: ExportJob[];
  totalCount: number;
  page: number;
  pageSize: number;
  summary: ExportSummary;
}
