import { HttpClient, HttpContext, provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { afterEach, describe, expect, it } from 'vitest';

import { SKIP_GLOBAL_LOADING } from '../http/skip-global-loading.context';
import { loadingInterceptor } from './loading.interceptor';
import { LoadingService } from '../services/loading.service';

describe('loadingInterceptor', () => {
  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
  });

  function setup(): { http: HttpClient; backend: HttpTestingController; loading: LoadingService } {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([loadingInterceptor])),
        provideHttpClientTesting(),
        LoadingService
      ]
    });
    return {
      http: TestBed.inject(HttpClient),
      backend: TestBed.inject(HttpTestingController),
      loading: TestBed.inject(LoadingService)
    };
  }

  it('clears the loading overlay when a request fails', () => {
    const { http, backend, loading } = setup();
    let failed = false;

    http.get('/api/orders').subscribe({
      error: () => {
        failed = true;
      }
    });
    expect(loading.isLoading()).toBe(true);

    backend.expectOne('/api/orders').flush('rejected', { status: 400, statusText: 'Bad Request' });

    expect(failed).toBe(true);
    expect(loading.isLoading()).toBe(false);
  });

  it('does not show the global overlay for a background request', () => {
    const { http, backend, loading } = setup();

    http
      .get('/api/inventory-definitions/availability', {
        context: new HttpContext().set(SKIP_GLOBAL_LOADING, true)
      })
      .subscribe();

    expect(loading.isLoading()).toBe(false);
    backend.expectOne('/api/inventory-definitions/availability').flush([]);
    expect(loading.isLoading()).toBe(false);
  });

  it('clears the loading overlay when a request succeeds', () => {
    const { http, backend, loading } = setup();

    http.get('/api/orders').subscribe();
    expect(loading.isLoading()).toBe(true);

    backend.expectOne('/api/orders').flush({ id: 1 });

    expect(loading.isLoading()).toBe(false);
  });
});
