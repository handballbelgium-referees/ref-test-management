import { registerLocaleData } from '@angular/common';
import { provideHttpClient, withXhr } from '@angular/common/http';
import {
  ApplicationConfig,
  ErrorHandler,
  effect,
  inject,
  isDevMode,
  LOCALE_ID,
  provideAppInitializer,
  provideBrowserGlobalErrorListeners,
  provideZonelessChangeDetection,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { provideRouter } from '@angular/router';
import { provideCatalogs } from './services/catalog-loader';
import { GlobalErrorHandler } from './services/global-error-handler';
import { ErrorReporter } from './services/error-reporter';

import { provideServiceWorker } from '@angular/service-worker';
import { Banner } from './services/banner';
import { TranslateService } from '@ngx-translate/core';
import { OrganizerSession } from './auth/services/organizer-session';
import { Auth } from './auth/services/auth';
import { OperationRecovery } from './ref-tests/services/operation-recovery';
import { operationIdLink } from './ref-tests/services/operation-id';
import { ApolloLink, InMemoryCache } from '@apollo/client';
import { ErrorLink } from '@apollo/client/link/error';
import { RetryLink } from '@apollo/client/link/retry';
import { getMainDefinition, relayStylePagination } from '@apollo/client/utilities';
import { provideApollo } from 'apollo-angular';
import { HttpLink } from 'apollo-angular/http';
import { Kind, OperationTypeNode } from 'graphql';
import { createClient } from 'graphql-sse';
import { forkJoin, from, Observable, of, switchMap, tap } from 'rxjs';
import { routes } from './app.routes';
import { LanguageConfig } from './services/language-config';

// Dynamic locale registration helper
function registerDynamicLocales() {
  const languageConfigService = inject(LanguageConfig);

  return languageConfigService.getAvailableLanguages().pipe(
    switchMap((enabledLanguages) => {
      const localeMap = {
        en: () => from(import('@angular/common/locales/en')),
        nl: () => from(import('@angular/common/locales/nl')),
        fr: () => from(import('@angular/common/locales/fr')),
        de: () => from(import('@angular/common/locales/de')),
      };

      const imports = enabledLanguages
        .map((langInfo) => {
          const langCode = langInfo.code;
          return localeMap[langCode as keyof typeof localeMap]
            ? localeMap[langCode as keyof typeof localeMap]().pipe(
                tap((localeModule) => registerLocaleData(localeModule.default, `${langCode}-BE`)),
              )
            : null;
        })
        .filter((obs) => obs !== null);

      return imports.length > 0 ? forkJoin(imports) : of([]);
    }),
  );
}

type VisibilityDocument = Pick<
  Document,
  'visibilityState' | 'addEventListener' | 'removeEventListener'
>;

export function createSseLink(
  sseClient: ReturnType<typeof createClient>,
  documentRef?: VisibilityDocument,
): ApolloLink {
  return new ApolloLink(
    (operation) =>
      new Observable((observer) => {
        const visibilityDocument = documentRef ?? document;
        let unsubscribe: (() => void) | null = null;
        let subscriptionGeneration = 0;

        const start = () => {
          const generation = ++subscriptionGeneration;
          // Cancel any in-flight attempt before starting a fresh one
          unsubscribe?.();
          unsubscribe = sseClient.subscribe<Record<string, unknown>, Record<string, unknown>>(
            {
              query: operation.query.loc?.source.body || '',
              variables: operation.variables,
            },
            {
              // graphql-sse completes a disposed sink, so ignore callbacks from replaced attempts.
              next: (data) => {
                if (generation === subscriptionGeneration) observer.next(data);
              },
              error: (err) => {
                if (generation === subscriptionGeneration) observer.error(err);
              },
              complete: () => {
                if (generation === subscriptionGeneration) observer.complete();
              },
            },
          );
        };

        // When the PWA returns from the background the SSE connection may be
        // dead. Force a fresh subscribe so events are never missed.
        const onVisibilityChange = () => {
          // The outer organizer link owns reconnection after the fresh account check.
          if (!operation.getContext()['organizerStream'] && visibilityDocument.visibilityState === 'visible') start();
        };

        visibilityDocument.addEventListener('visibilitychange', onVisibilityChange);
        start();

        return () => {
          visibilityDocument.removeEventListener('visibilitychange', onVisibilityChange);
          subscriptionGeneration++;
          unsubscribe?.();
        };
      }),
  );
}

export function createAppApolloCache(): InMemoryCache {
  return new InMemoryCache({
    typePolicies: {
      Query: {
        fields: {
          refTests: relayStylePagination(['where', 'order']),
          auditLogs: relayStylePagination(['where', 'order']),
        },
      },
    },
  });
}

/** Token lookup can enqueue expiration. Only ordinary reads and idempotent start may replay. */
export function mayRetry(count: number, operation: Pick<ApolloLink.Operation, 'operationName' | 'query'>) {
  if (count > 3 || ['GetRefTestByToken', 'GetEnabledLanguages'].includes(operation.operationName ?? '')) return false;
  const definition = getMainDefinition(operation.query);
  return definition.kind === Kind.OPERATION_DEFINITION &&
    (definition.operation === OperationTypeNode.QUERY ||
      (definition.operation === OperationTypeNode.MUTATION && operation.operationName === 'StartRefTest'));
}

export const appConfig: ApplicationConfig = {
  providers: [
    provideZonelessChangeDetection(),
    { provide: ErrorHandler, useClass: GlobalErrorHandler },
    provideBrowserGlobalErrorListeners(),
    provideRouter(routes),
    provideHttpClient(withXhr()),
    provideAppInitializer(() => {
      const languageConfigService = inject(LanguageConfig);
      return registerDynamicLocales().pipe(
        switchMap(() => languageConfigService.initializeLanguages()),
      );
    }),
    {
      provide: LOCALE_ID,
      useFactory: () => {
        const languageConfigService = inject(LanguageConfig);
        return `${languageConfigService.initialLanguage}-BE`;
      },
    },
    provideCatalogs(),
    {
      provide: OperationRecovery,
      useFactory: () => {
        const translate = inject(TranslateService);
        return new OperationRecovery((key) => window.confirm(translate.instant('app.' + key)));
      },
    },
    provideAppInitializer(() => {
      const auth = inject(Auth);
      const recovery = inject(OperationRecovery);
      const organizer = inject(OrganizerSession);
      // Synchronous so a poll or reconnect cannot slip through before the next render.
      auth.authenticationState$.pipe(takeUntilDestroyed()).subscribe(state => {
        if (state.status === 'checking') organizer.pause();
      });
      let owner: string | null | undefined;
      effect(() => {
        const user = auth.user();
        const next = auth.authenticationState().status === 'unauthenticated' ? null : user?.sub;
        if (next !== undefined && owner !== next) {
          owner = next;
          recovery.bind(next);
        }
      });
    }),
    provideApollo(
      () => {
        const httpLink = inject(HttpLink);
        const reporter = inject(ErrorReporter);

        // HTTP link for queries and mutations
        const http = httpLink.create({
          uri: '/graphql',
          withCredentials: true,
        });

        // One shared SSE client for all subscription operations.
        // retryAttempts: Infinity ensures it keeps reconnecting if the connection
        // drops (e.g. network blip or server restart).
        const sseClient = createClient({
          url: '/graphql',
          credentials: 'include',
          // Prevent the Angular Service Worker from intercepting SSE connections,
          // which would break subscriptions in PWA mode.
          headers: {
            'ngsw-bypass': 'true',
          },
          retryAttempts: Infinity,
          retry: async (retries: number) => {
            // Exponential backoff capped at 10 s
            await new Promise((resolve) =>
              setTimeout(resolve, Math.min(1_000 * 2 ** retries, 10_000)),
            );
          },
        });

        const sseLink = createSseLink(sseClient);

        const banner = inject(Banner);
        const translate = inject(TranslateService);
        const operationIds = operationIdLink(inject(OperationRecovery),
          () => banner.warning(translate.instant('app.unknown_outcome')));
        const retryLink = new RetryLink({
          delay: { initial: 300, max: 3000, jitter: true },
          attempts: mayRetry,
        });

        // Every GraphQL and network failure passes through here on its way back up the chain, so
        // this is the one place that knows an operation failed. It only observes — returning a
        // value would retry the operation, which is RetryLink's job. Components still handle their
        // own errors; this exists so a failure nobody handled is not completely invisible.
        //
        // The operation name is safe to record because it is developer-authored. The error itself
        // is not, so it goes through ErrorReporter, which withholds the contents in production.
        const errorLink = new ErrorLink(({ error, operation }) => {
          const containsParticipantCredential =
            operation.operationName === 'GetRefTestByToken' ||
            operation.operationName === 'CreateRefTestSession' ||
            operation.operationName === 'AcceptPrivacyNotice' ||
            operation.operationName === 'StartRefTest' ||
            operation.operationName === 'SaveRefTestProgress' ||
            operation.operationName === 'CompleteRefTest' ||
            operation.operationName === 'WithdrawConsent' ||
            operation.operationName === 'RefTestSessionLock';
          const containsPrivacyChallengeCredential =
            operation.operationName === 'RequestPersonalDataExport' ||
            operation.operationName === 'ConfirmPersonalDataExport' ||
            operation.operationName === 'RequestPrivacyWithdrawal' ||
            operation.operationName === 'ConfirmPrivacyWithdrawal';
          const reportedError = containsParticipantCredential
            ? new Error('Participant credential operation failed.')
            : containsPrivacyChallengeCredential
              ? new Error('Privacy challenge operation failed.')
            : error;
          reporter.report(`graphql:${operation.operationName ?? 'anonymous'}`, reportedError);
        });

        // Split link: use SSE for subscriptions, http (with retry) for everything else
        const transport = ApolloLink.split(
          ({ query }) => {
            const definition = getMainDefinition(query);
            return (
              definition.kind === Kind.OPERATION_DEFINITION &&
              definition.operation === OperationTypeNode.SUBSCRIPTION
            );
          },
          sseLink,
          ApolloLink.from([operationIds, retryLink, http]),
        );

        // errorLink sits above the split so subscription failures are reported too, and above
        // retryLink so an operation is reported once after its retries are exhausted rather than
        // once per failed attempt.
        const cache = createAppApolloCache();
        const link = ApolloLink.from([inject(OrganizerSession).link(cache), errorLink, transport]);

        return {
          link,
          cache,
        };
      },
      {
        useMutationLoading: true,
      },
    ),
    provideServiceWorker('ngsw-worker.js', {
      enabled: !isDevMode(),
      registrationStrategy: 'registerWhenStable:30000',
    }),
  ],
};
