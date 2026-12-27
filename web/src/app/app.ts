import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { forkJoin, of } from 'rxjs';
import { catchError } from 'rxjs/operators';
import { ExportApiService } from './export-api.service';
import {
  CreateExportRequest,
  ExportFormat,
  ExportJob,
  ExportSummary,
  OrderRegion,
  OrderStatus,
} from './models';

export type StatusFilterTab = 'All' | 'Processing' | 'Completed' | 'Failed';

interface TimelineEntry {
  dotClass: string;
  title: string;
  time: string;
  timeClass: string;
}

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
  readonly statusTabs: StatusFilterTab[] = ['All', 'Processing', 'Completed', 'Failed'];
  readonly pageSize = 20;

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

  readonly statusTab = signal<StatusFilterTab>('All');
  readonly selectedIds = signal<Set<string>>(new Set());
  readonly activeDrawerJobId = signal<string | null>(null);

  readonly loading = signal(false);
  readonly submitting = signal(false);
  readonly autoRefresh = signal(true);
  readonly refreshing = signal(false);
  readonly bulkWorking = signal(false);
  readonly feedback = signal<{ type: 'success' | 'error'; text: string } | null>(null);

  // Form state
  format: ExportFormat = 'Csv';
  fromDate = '';
  toDate = '';
  statusFilter = '';
  regionFilter = '';
  simulateFailure = false;

  readonly filteredJobs = computed(() => {
    const tab = this.statusTab();
    const list = this.jobs();
    if (tab === 'All') return list;
    if (tab === 'Processing') {
      return list.filter((j) => j.status === 'Processing' || j.status === 'Pending');
    }
    return list.filter((j) => j.status === tab);
  });

  readonly selectedJobs = computed(() => {
    const ids = this.selectedIds();
    return this.filteredJobs().filter((j) => ids.has(j.id));
  });

  readonly allVisibleSelected = computed(() => {
    const visible = this.filteredJobs();
    if (visible.length === 0) return false;
    const ids = this.selectedIds();
    return visible.every((j) => ids.has(j.id));
  });

  readonly activeDrawerJob = computed(() => {
    const id = this.activeDrawerJobId();
    if (!id) return null;
    return this.jobs().find((j) => j.id === id) ?? null;
  });

  readonly hasActiveJobs = computed(() =>
    this.jobs().some((j) => j.status === 'Pending' || j.status === 'Processing'),
  );

  readonly failedJobsCount = computed(() =>
    this.jobs().filter((j) => j.status === 'Failed').length,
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

  readonly canRetrySelected = computed(() =>
    this.selectedJobs().some((j) => j.status === 'Failed' || j.status === 'Cancelled'),
  );

  readonly canCancelSelected = computed(() =>
    this.selectedJobs().some((j) => j.status === 'Pending' || j.status === 'Processing'),
  );

  readonly canDownloadSelected = computed(() =>
    this.selectedJobs().some((j) => j.status === 'Completed'),
  );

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

  setStatusTab(tab: StatusFilterTab): void {
    this.statusTab.set(tab);
    this.clearSelection();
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
        // Prune selected IDs that are no longer on the current page
        const valid = new Set(res.items.map((j) => j.id));
        const current = this.selectedIds();
        if (current.size > 0) {
          const next = new Set([...current].filter((id) => valid.has(id)));
          if (next.size !== current.size) this.selectedIds.set(next);
        }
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

  retryAllFailed(): void {
    const failed = this.jobs().filter((j) => j.status === 'Failed');
    if (failed.length === 0 || this.bulkWorking()) return;

    this.bulkWorking.set(true);
    forkJoin(failed.map((j) => this.api.retry(j.id).pipe(catchError(() => of(null))))).subscribe(() => {
      this.bulkWorking.set(false);
      this.showFeedback('success', `Re-queued ${failed.length} failed job(s).`);
      this.loadJobs(false);
    });
  }

  toggleRowSelection(jobId: string, event: Event): void {
    event.stopPropagation();
    const next = new Set(this.selectedIds());
    if (next.has(jobId)) {
      next.delete(jobId);
    } else {
      next.add(jobId);
    }
    this.selectedIds.set(next);
  }

  toggleSelectAll(): void {
    if (this.allVisibleSelected()) {
      this.clearSelection();
    } else {
      this.selectedIds.set(new Set(this.filteredJobs().map((j) => j.id)));
    }
  }

  clearSelection(): void {
    this.selectedIds.set(new Set());
  }

  isSelected(jobId: string): boolean {
    return this.selectedIds().has(jobId);
  }

  retrySelected(): void {
    const targets = this.selectedJobs().filter((j) => j.status === 'Failed' || j.status === 'Cancelled');
    if (targets.length === 0 || this.bulkWorking()) return;

    this.bulkWorking.set(true);
    forkJoin(targets.map((j) => this.api.retry(j.id).pipe(catchError(() => of(null))))).subscribe(() => {
      this.bulkWorking.set(false);
      this.clearSelection();
      this.showFeedback('success', `Re-queued ${targets.length} selected job(s).`);
      this.loadJobs(false);
    });
  }

  cancelSelected(): void {
    const targets = this.selectedJobs().filter((j) => j.status === 'Pending' || j.status === 'Processing');
    if (targets.length === 0 || this.bulkWorking()) return;

    this.bulkWorking.set(true);
    forkJoin(targets.map((j) => this.api.cancel(j.id).pipe(catchError(() => of(null))))).subscribe(() => {
      this.bulkWorking.set(false);
      this.clearSelection();
      this.showFeedback('success', `Cancelled ${targets.length} selected job(s).`);
      this.loadJobs(false);
    });
  }

  downloadSelected(): void {
    const targets = this.selectedJobs().filter((j) => j.status === 'Completed');
    for (const job of targets) {
      const link = document.createElement('a');
      link.href = this.api.downloadUrl(job.id);
      link.download = job.filePath ?? `orders-${this.shortId(job.id)}.${job.format.toLowerCase()}`;
      document.body.appendChild(link);
      link.click();
      link.remove();
    }
  }

  openDrawer(job: ExportJob, event: Event): void {
    const target = event.target as HTMLElement;
    if (target.closest('button') || target.closest('a') || target.closest('input[type="checkbox"]')) {
      return;
    }
    this.activeDrawerJobId.set(job.id);
  }

  closeDrawer(): void {
    this.activeDrawerJobId.set(null);
  }

  downloadUrl(job: ExportJob): string {
    return this.api.downloadUrl(job.id);
  }

  prevPage(): void {
    if (this.page() <= 1) return;
    this.page.update((p) => p - 1);
    this.clearSelection();
    this.loadJobs(true);
  }

  nextPage(): void {
    if (!this.hasNextPage()) return;
    this.page.update((p) => p + 1);
    this.clearSelection();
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

  dateRangeLabel(job: ExportJob): string {
    if (!job.filters.fromDate && !job.filters.toDate) return 'All dates';
    return `${job.filters.fromDate ?? 'Any'} – ${job.filters.toDate ?? 'Any'}`;
  }

  queueName(job: ExportJob): string {
    return job.status === 'Failed' ? 'exports.dlq' : 'exports.jobs';
  }

  routingKey(job: ExportJob): string {
    return job.status === 'Failed' ? 'export.dead' : 'export.requested';
  }

  timelineFor(job: ExportJob): TimelineEntry[] {
    const entries: TimelineEntry[] = [
      {
        dotClass: 'dot-success',
        title: 'Queued via transactional outbox',
        time: this.relativeTime(job.createdAt),
        timeClass: 'muted',
      },
    ];

    if (job.startedAt) {
      entries.push({
        dotClass: job.status === 'Processing' ? 'dot-info pulse' : 'dot-success',
        title: `Picked up by worker (attempt ${job.attemptCount}/${job.maxAttempts})`,
        time: this.relativeTime(job.startedAt),
        timeClass: job.status === 'Processing' ? 'text-info' : 'muted',
      });
    } else if (job.status === 'Pending') {
      entries.push({
        dotClass: 'dot-neutral',
        title: 'Waiting for available worker',
        time: 'Queued',
        timeClass: 'muted',
      });
    }

    if (job.status === 'Processing') {
      entries.push({
        dotClass: 'dot-info pulse',
        title: `Streaming rows: ${job.processedRows.toLocaleString('en-US')} / ${job.totalRows.toLocaleString('en-US')}`,
        time: 'In progress',
        timeClass: 'text-info',
      });
    } else if (job.status === 'Completed' && job.completedAt) {
      entries.push({
        dotClass: 'dot-success',
        title: `Exported ${job.processedRows.toLocaleString('en-US')} rows (${job.format.toUpperCase()})`,
        time: this.relativeTime(job.completedAt),
        timeClass: 'text-success',
      });
    } else if (job.status === 'Failed' && job.completedAt) {
      entries.push({
        dotClass: 'dot-danger',
        title: job.errorMessage ?? 'Exhausted retry attempts — routed to DLQ',
        time: this.relativeTime(job.completedAt),
        timeClass: 'text-danger',
      });
    } else if (job.status === 'Cancelled' && job.completedAt) {
      entries.push({
        dotClass: 'dot-neutral',
        title: 'Cancelled by operator',
        time: this.relativeTime(job.completedAt),
        timeClass: 'muted',
      });
    }

    return entries;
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

  rowCountLabel(job: ExportJob): string {
    if (job.totalRows === 0) {
      return job.status === 'Completed' ? '0 / 0' : 'Waiting…';
    }
    return `${job.processedRows.toLocaleString('en-US')} / ${job.totalRows.toLocaleString('en-US')}`;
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
