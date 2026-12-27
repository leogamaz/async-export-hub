import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ExportApiService } from './export-api.service';
import {
  CreateExportRequest,
  ExportFormat,
  ExportJob,
  ExportSummary,
  OrderRegion,
  OrderStatus,
} from './models';

@Component({
  selector: 'app-root',
  imports: [FormsModule],
  templateUrl: './app.html',
  styleUrl: './app.css',
})
export class App implements OnInit, OnDestroy {
  private readonly api = inject(ExportApiService);
  private pollTimer: ReturnType<typeof setInterval> | null = null;

  readonly orderStatuses: OrderStatus[] = ['Pending', 'Paid', 'Shipped', 'Delivered', 'Cancelled'];
  readonly regions: OrderRegion[] = ['North', 'South', 'East', 'West'];
  readonly pageSize = 10;

  readonly jobs = signal<ExportJob[]>([]);
  readonly totalCount = signal(0);
  readonly page = signal(1);
  readonly summary = signal<ExportSummary>({
    total: 0,
    active: 0,
    completed: 0,
    failed: 0,
    cancelled: 0,
  });

  readonly loading = signal(false);
  readonly submitting = signal(false);
  readonly autoRefresh = signal(true);
  readonly feedback = signal<{ type: 'success' | 'error'; text: string } | null>(null);
  readonly refreshing = signal(false);

  // Form state
  format: ExportFormat = 'Csv';
  fromDate = '';
  toDate = '';
  statusFilter = '';
  regionFilter = '';
  simulateFailure = false;

  readonly hasActiveJobs = computed(() =>
    this.jobs().some((j) => j.status === 'Pending' || j.status === 'Processing'),
  );

  readonly successRate = computed(() => {
    const s = this.summary();
    if (s.total === 0) return '—';
    return `${((s.completed / s.total) * 100).toFixed(1)}% success`;
  });

  readonly rangeLabel = computed(() => {
    const total = this.totalCount();
    if (total === 0) return '0';
    const start = (this.page() - 1) * this.pageSize + 1;
    const end = Math.min(this.page() * this.pageSize, total);
    return `${start}–${end}`;
  });

  readonly hasNextPage = computed(() => this.page() * this.pageSize < this.totalCount());

  ngOnInit(): void {
    this.loadJobs(true);
    this.pollTimer = setInterval(() => {
      if (this.autoRefresh() && this.hasActiveJobs()) {
        this.loadJobs(false);
      }
    }, 2000);
  }

  ngOnDestroy(): void {
    if (this.pollTimer) {
      clearInterval(this.pollTimer);
    }
  }

  setFormat(fmt: ExportFormat): void {
    this.format = fmt;
  }

  toggleAutoRefresh(): void {
    this.autoRefresh.update((v) => !v);
  }

  manualRefresh(): void {
    this.refreshing.set(true);
    this.loadJobs(false, () => {
      setTimeout(() => this.refreshing.set(false), 350);
    });
  }

  loadJobs(showLoading = false, done?: () => void): void {
    if (showLoading) this.loading.set(true);
    this.api.list(this.page(), this.pageSize).subscribe({
      next: (res) => {
        this.jobs.set(res.items);
        this.totalCount.set(res.totalCount);
        this.summary.set(res.summary);
        this.loading.set(false);
        done?.();
      },
      error: (err) => {
        this.loading.set(false);
        this.showFeedback('error', this.extractError(err, 'Could not reach the Export Hub API.'));
        done?.();
      },
    });
  }

  queueExport(): void {
    if (this.submitting()) return;
    if (this.fromDate && this.toDate && this.fromDate > this.toDate) {
      this.showFeedback('error', 'From Date cannot be later than To Date.');
      return;
    }

    const request: CreateExportRequest = {
      format: this.format,
      fromDate: this.fromDate || null,
      toDate: this.toDate || null,
      status: (this.statusFilter as OrderStatus) || null,
      region: (this.regionFilter as OrderRegion) || null,
      simulateFailure: this.simulateFailure,
    };

    const idempotencyKey =
      typeof crypto !== 'undefined' && 'randomUUID' in crypto
        ? crypto.randomUUID()
        : `${Date.now()}-${Math.random().toString(16).slice(2)}`;

    this.submitting.set(true);
    this.api.create(request, idempotencyKey).subscribe({
      next: (job) => {
        this.submitting.set(false);
        this.page.set(1);
        this.showFeedback('success', `Queued ${job.format.toUpperCase()} job ${this.shortId(job.id)} via outbox.`);
        this.loadJobs(false);
      },
      error: (err) => {
        this.submitting.set(false);
        this.showFeedback('error', this.extractError(err, 'Failed to queue export job.'));
      },
    });
  }

  cancelJob(job: ExportJob): void {
    this.api.cancel(job.id).subscribe({
      next: () => {
        this.showFeedback('success', `Cancelled job ${this.shortId(job.id)}.`);
        this.loadJobs(false);
      },
      error: (err) => this.showFeedback('error', this.extractError(err, 'Unable to cancel job.')),
    });
  }

  retryJob(job: ExportJob): void {
    this.api.retry(job.id).subscribe({
      next: () => {
        this.showFeedback('success', `Re-queued job ${this.shortId(job.id)} via outbox.`);
        this.loadJobs(false);
      },
      error: (err) => this.showFeedback('error', this.extractError(err, 'Unable to retry job.')),
    });
  }

  downloadUrl(job: ExportJob): string {
    return this.api.downloadUrl(job.id);
  }

  prevPage(): void {
    if (this.page() <= 1) return;
    this.page.update((p) => p - 1);
    this.loadJobs(true);
  }

  nextPage(): void {
    if (!this.hasNextPage()) return;
    this.page.update((p) => p + 1);
    this.loadJobs(true);
  }

  shortId(id: string): string {
    return `exp_${id.replace(/-/g, '').slice(0, 6)}`;
  }

  filterLabel(job: ExportJob): string {
    const parts: string[] = [];
    parts.push(job.filters.status ?? 'All Statuses');
    parts.push(job.filters.region ?? 'All Regions');
    if (job.filters.fromDate || job.filters.toDate) {
      parts.push(`${job.filters.fromDate ?? '…'} → ${job.filters.toDate ?? '…'}`);
    }
    return parts.join(' · ');
  }

  relativeTime(iso: string): string {
    const diffSec = Math.max(0, Math.floor((Date.now() - new Date(iso).getTime()) / 1000));
    if (diffSec < 60) return `${diffSec}s ago`;
    const min = Math.floor(diffSec / 60);
    if (min < 60) return `${min}m ago`;
    const hr = Math.floor(min / 60);
    if (hr < 24) return `${hr}h ago`;
    return `${Math.floor(hr / 24)}d ago`;
  }

  progressText(job: ExportJob): string {
    const processed = job.processedRows.toLocaleString('en-US');
    const total = job.totalRows.toLocaleString('en-US');
    if (job.totalRows === 0) {
      return job.status === 'Completed' ? '0 / 0 · 100%' : 'Waiting for count…';
    }
    return `${processed} / ${total} · ${job.progressPercent}%`;
  }

  private showFeedback(type: 'success' | 'error', text: string): void {
    this.feedback.set({ type, text });
    setTimeout(() => {
      if (this.feedback()?.text === text) {
        this.feedback.set(null);
      }
    }, 3500);
  }

  private extractError(err: unknown, fallback: string): string {
    const e = err as { error?: { message?: string; title?: string; errors?: Record<string, string[]> } };
    if (e?.error?.errors) {
      const first = Object.values(e.error.errors).flat()[0];
      if (first) return first;
    }
    return e?.error?.message ?? e?.error?.title ?? fallback;
  }
}
