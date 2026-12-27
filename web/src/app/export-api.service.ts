import { Injectable, inject } from '@angular/core';
import { HttpClient, HttpHeaders, HttpParams } from '@angular/common/http';
import { Observable } from 'rxjs';
import { CreateExportRequest, ExportJob, ExportJobListResponse } from './models';

@Injectable({ providedIn: 'root' })
export class ExportApiService {
  private readonly http = inject(HttpClient);
  private readonly baseUrl = '/api/v1/exports';

  list(page = 1, pageSize = 10): Observable<ExportJobListResponse> {
    const params = new HttpParams()
      .set('page', page)
      .set('pageSize', pageSize);
    return this.http.get<ExportJobListResponse>(this.baseUrl, { params });
  }

  create(request: CreateExportRequest, idempotencyKey: string): Observable<ExportJob> {
    const headers = new HttpHeaders({ 'Idempotency-Key': idempotencyKey });
    return this.http.post<ExportJob>(this.baseUrl, request, { headers });
  }

  cancel(id: string): Observable<ExportJob> {
    return this.http.post<ExportJob>(`${this.baseUrl}/${id}/cancel`, {});
  }

  retry(id: string): Observable<ExportJob> {
    return this.http.post<ExportJob>(`${this.baseUrl}/${id}/retry`, {});
  }

  downloadUrl(id: string): string {
    return `${this.baseUrl}/${id}/download`;
  }
}
