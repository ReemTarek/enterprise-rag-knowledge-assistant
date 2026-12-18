import { HttpBackend, HttpXhrBackend } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideAppHttpClient } from './http-client.providers';

describe('provideAppHttpClient', () => {
  it('HttpClient_UsesTheXhrBackend_BecauseFetchCannotReportUploadProgress', () => {
    // Angular's default backend is fetch, which never reports upload progress: the document upload bar would stay at 0.
    TestBed.configureTestingModule({ providers: [provideAppHttpClient()] });

    expect(TestBed.inject(HttpBackend)).toBeInstanceOf(HttpXhrBackend);
  });
});
