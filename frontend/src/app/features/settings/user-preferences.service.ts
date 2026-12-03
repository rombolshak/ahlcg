import { Provider } from '@angular/core';
import { DEFAULT_SETTINGS, SettingsService, STORAGE_KEY_SUFFIX } from '@core/settings/settings.service';
import { TranslocoService } from '@jsverse/transloco';
import { type } from 'arktype';

const userPreferences = type({
  lang: 'string',
});

export type UserPreferences = typeof userPreferences.infer;

export const USER_PREFERENCES_SUFFIX = 'user-preferences';

export function provideUserPreferencesService(): Provider {
  return [
    { provide: STORAGE_KEY_SUFFIX, useValue: USER_PREFERENCES_SUFFIX },
    {
      provide: DEFAULT_SETTINGS,
      useFactory: (transloco: TranslocoService) => {
        const available = transloco.getAvailableLangs();
        const preferred = navigator.languages.find(lang => available.some(a => (typeof a === 'string' ? a === lang : a.id === lang)));

        return userPreferences.assert({
          lang: preferred ?? transloco.getDefaultLang(),
        });
      },
      deps: [TranslocoService],
    },
    {
      provide: SettingsService<UserPreferences>,
    },
  ];
}
