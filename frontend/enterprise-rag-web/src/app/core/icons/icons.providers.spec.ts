import { ApplicationInitStatus } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { MatIconRegistry } from '@angular/material/icon';
import { provideAppIcons } from './icons.providers';

describe('provideAppIcons', () => {
  it('IconRegistry_DefaultFontSet_IsSelfHostedSymbolsFont', async () => {
    TestBed.configureTestingModule({ providers: [provideAppIcons()] });
    await TestBed.inject(ApplicationInitStatus).donePromise;

    const registry = TestBed.inject(MatIconRegistry);

    expect(registry.getDefaultFontSetClass()).toEqual([
      'material-symbols-outlined',
      'mat-ligature-font',
    ]);
  });
});
