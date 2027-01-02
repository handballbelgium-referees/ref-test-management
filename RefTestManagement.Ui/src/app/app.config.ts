import { registerLocaleData } from '@angular/common';
import { HttpHeaders, provideHttpClient, withXhr } from '@angular/common/http';
import {
  ApplicationConfig,
  ErrorHandler,
  inject,
  Injector,
  isDevMode,
  LOCALE_ID,
  provideAppInitializer,
  provideBrowserGlobalErrorListeners,
  provideZonelessChangeDetection,
} from '@angular/core';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { NavigationStart, provideRouter, Router } from '@angular/router';
import { provideTranslateService } from '@ngx-translate/core';
import { provideTranslateHttpLoader } from '@ngx-translate/http-loader';
import { GlobalErrorHandler } from './services/global-error-handler';
import { ErrorReporter } from './services/error-reporter';

import { provideServiceWorker } from '@angular/service-worker';
import { ApolloLink, CombinedGraphQLErrors, InMemoryCache } from '@apollo/client';
import { ErrorLink } from '@apollo/client/link/error';
import { RetryLink } from '@apollo/client/link/retry';
import { getMainDefinition, relayStylePagination } from '@apollo/client/utilities';
import { provideApollo } from 'apollo-angular';
import { HttpLink } from 'apollo-angular/http';
import { Kind, OperationTypeNode } from 'graphql';
import { createClient } from 'graphql-sse';
import { EMPTY, filter, first, forkJoin, from, Observable, of, switchMap, takeUntil, takeWhile, tap, timeout } from 'rxjs';
import { routes } from './app.routes';
import { StaffSession } from './auth/services/staff-session';
import { audience, resumeStaffStreams, staffDispatchLink, staffSessionLink, staffStreamLink } from './auth/services/staff-transport';
import { LanguageConfig } from './services/language-config';

const participantGroupOperations = [
  'GetParticipantGroups',
  'GetParticipantGroupMembers',
  'CreateParticipantGroup',
  'RenameParticipantGroup',
  'RetireParticipantGroup',
  'AddParticipantGroupMember',
  'CorrectParticipantGroupMember',
  'RemoveParticipantGroupMember',
  'RenewParticipantGroupMember',
  'CreateRefTestsFromGroups',
];

const privateOperations = new Set([
  'GetEnabledLanguages',
  'GetPrivacyNotice',
  'AcceptPrivacyNotice',
  'GetExamCreationDefaults',
  'CreateRefTests',
  'UpdateRefTestDetails',
  'CreateExamSession',
  ...participantGroupOperations,
  'GetApplicationSettings',
  'PreviewApplicationSettings',
  'ApplyApplicationSettings',
  'PreviewMailboxReview',
  'ApplyMailboxReview',
  'GetRefTestTemplates',
  'PreviewRefTestTemplate',
  'CreateRefTestTemplate',
  'UpdateRefTestTemplate',
  'RetireRefTestTemplate',
]);

const staffSubscriptions = new Set(['RefTestsUpdated', 'RefTestUpdated', 'ExamSessionsInvalidated']);
const capabilityRefusals = new Set([
  'FEATURE_DISABLED', 'SETTINGS_UNAVAILABLE', 'REPORT_FORMATS_STALE',
  'GROUP_FORBIDDEN', 'GROUP_SELECTION_UNAVAILABLE',
]);

function refused(value: unknown, depth = 0): boolean {
  if (!value || typeof value !== 'object' || depth > 4) return false;
  if ('errorCode' in value && typeof value.errorCode === 'string' && capabilityRefusals.has(value.errorCode)) {
    return true;
  }
  // Mutation conventions may nest the result inside a payload and per-row failures in errors.
  return Object.values(value).some((item) => refused(item, depth + 1));
}

async function loadCapabilities(injector: Injector) {
  const { FeatureCapabilities } = await import('./services/feature-capabilities');
  return injector.get(FeatureCapabilities);
}

function capabilityLink(injector: Injector): ApolloLink {
  return new ApolloLink((operation, forward) => {
    const name = operation.operationName ?? '';
    if (staffSubscriptions.has(name)) {
      return from(loadCapabilities(injector)).pipe(switchMap((features) => {
        if (!features.has('StaffLiveUpdates')) return EMPTY;
        const refresh = () => void features.refresh();
        return forward(operation).pipe(
          tap({ complete: refresh, error: refresh }),
          takeUntil(features.staffUpdatesStopped$),
          takeWhile(() => features.has('StaffLiveUpdates')),
        );
      }));
    }

    // Resolve lazily. Participant sessions and privacy subscriptions never depend on staff state.
    const definition = getMainDefinition(operation.query);
    const mutation = definition.kind === Kind.OPERATION_DEFINITION &&
      definition.operation === OperationTypeNode.MUTATION;
    const save = name === 'ApplyApplicationSettings';
    const roster = participantGroupOperations.includes(name) || name === 'CreateExamSession';
    const invalidate = () => void loadCapabilities(injector)
      .then((features) => features.refresh(true)).catch(() => undefined);
    return forward(operation).pipe(tap({
      next: (result) => {
        if (save || result.errors?.some((error) => {
          const code = error.extensions?.['code'];
          return typeof code === 'string' && (capabilityRefusals.has(code) || (roster && code.startsWith('AUTH_')));
        }) || (mutation && refused(result.data))) {
          invalidate();
        }
      },
      error: (error: unknown) => {
        // A dropped save response does not establish whether the new settings committed.
        const status = error && typeof error === 'object'
          ? 'statusCode' in error ? error.statusCode : 'status' in error ? error.status : null : null;
        if (save || (roster && (status === 401 || status === 403))) invalidate();
      },
    }));
  });
}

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
          if (visibilityDocument.visibilityState === 'visible') start();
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

/** Initialize one shared client only when an admitted subscription reaches the link. */
export function lazySseLink(load: () => Promise<ReturnType<typeof createClient>>): ApolloLink {
  let pending: Promise<ApolloLink> | undefined;
  return new ApolloLink((operation, forward) => {
    pending ??= load().then((client) => createSseLink(client)).catch((error: unknown) => {
      pending = undefined;
      throw error;
    });
    // Unsubscribing during initialization disconnects the observer before it can open a stream.
    return from(pending).pipe(switchMap((link) => link.request(operation, forward)));
  });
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

export const appConfig: ApplicationConfig = {
  providers: [
    provideZonelessChangeDetection(),
    { provide: ErrorHandler, useClass: GlobalErrorHandler },
    provideBrowserGlobalErrorListeners(),
    provideRouter(routes),
    provideHttpClient(withXhr()),
    provideAppInitializer(() => {
      // Start staff refreshes on the first staff-capable page without delaying routing or
      // loading staff services for a participant invitation or a privacy confirmation.
      const injector = inject(Injector);
      inject(Router).events.pipe(
        filter((event) => event instanceof NavigationStart &&
          !/^\/(?:ref-test|privacy|cookies)(?:[/?#;]|$)/.test(event.url)),
        first(),
        takeUntilDestroyed(),
      ).subscribe(() => void loadCapabilities(injector).catch(() => undefined));
    }),
    provideAppInitializer(() => {
      const languageConfigService = inject(LanguageConfig);
      return registerDynamicLocales().pipe(
        timeout(15_000),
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
    provideTranslateService({
      loader: provideTranslateHttpLoader({
        prefix: '/i18n/',
        suffix: '.json',
        enforceLoading: true,
      }),
    }),
    provideApollo(
      () => {
        const httpLink = inject(HttpLink);
        const reporter = inject(ErrorReporter);
        const injector = inject(Injector);

        // HTTP link for queries and mutations
        const http = httpLink.create({
          uri: '/graphql',
          withCredentials: true,
        });

        // Participant streams are independent from staff identity and capability checks.
        // retryAttempts: Infinity ensures it keeps reconnecting if the connection
        // drops (e.g. network blip or server restart).
        const sseLink = lazySseLink(async () => {
          return createClient({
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
        });

        // The standard transport retries automatically on network errors. Queries also retry on
        // GraphQL execution errors since re-running a read is always safe, and so does
        // StartRefTest specifically (it just returns the already-started session). Other
        // mutations are left alone on GraphQL errors since they may not be idempotent.
        const retryLink = new RetryLink({
          delay: { initial: 300, max: 3000, jitter: true },
          attempts: (count, operation, error) => {
            if (count > 3) return false;
            if (operation.operationName === 'StartRefTest') return true;
            if (audience(operation) === 'staff') {
              const owner = operation.getContext()['staffOwner'];
              const errorStatus = 'status' in error ? error.status : 'statusCode' in error ? error.statusCode : null;
              if (!owner || owner.lifetime.aborted || errorStatus === 401 || errorStatus === 403 || errorStatus === 409) return false;
              return operation.operationType === OperationTypeNode.QUERY;
            }
            const definition = getMainDefinition(operation.query);
            const isQuery =
              definition.kind === Kind.OPERATION_DEFINITION &&
              definition.operation === OperationTypeNode.QUERY;
            return isQuery || !CombinedGraphQLErrors.is(error);
          },
        });

        // Only public GraphQL and network failures pass through this observer.
        // Components still handle their own errors. Private responses stay out of telemetry.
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

        // Standard transport uses SSE for subscriptions and HTTP with retry otherwise.
        const cache = createAppApolloCache();
        const session = inject(StaffSession);
        const dispatch = staffDispatchLink(session);
        const transport = ApolloLink.split(
          ({ query }) => {
            const definition = getMainDefinition(query);
            return (
              definition.kind === Kind.OPERATION_DEFINITION &&
              definition.operation === OperationTypeNode.SUBSCRIPTION
            );
          },
          ApolloLink.split(op => audience(op) === 'public', sseLink, dispatch.concat(staffStreamLink(session))),
          ApolloLink.from([retryLink, dispatch, http]),
        );

        // errorLink sits above the split so subscription failures are reported too, and above
        // retryLink so an operation is reported once after its retries are exhausted rather than
        // once per failed attempt.
        // Route every staff mutation outside RetryLink, including report and bulk writes.
        // An offer belongs to one invitation and display language. Only a fresh participant
        // choice can retry a lost acceptance. Ordinary reads and idempotent Start keep retries.
        // Apollo cache and query deduplication are disabled at the call site, before links run.
        const privateHttp = httpLink.create({
          uri: '/graphql',
          withCredentials: true,
          headers: new HttpHeaders({ 'Cache-Control': 'no-store', 'ngsw-bypass': 'true' }),
        });
        const link = ApolloLink.split(
          operation => privateOperations.has(operation.operationName ?? '') ||
            (operation.operationName === 'GetRefTestByToken' && operation.variables['includeNotice'] === true) ||
            (operation.operationType === OperationTypeNode.MUTATION && audience(operation) === 'staff'),
          dispatch.concat(privateHttp),
          ApolloLink.split(op => audience(op) === 'public', errorLink.concat(transport), transport),
        );

        return {
          link: ApolloLink.from([
            resumeStaffStreams(session), staffSessionLink(session, cache), capabilityLink(injector), link,
          ]),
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
