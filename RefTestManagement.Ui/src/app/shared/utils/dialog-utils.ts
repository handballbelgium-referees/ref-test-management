import { effect, inject, Injector, Signal, signal } from '@angular/core';
import { Banner, IsolatedBannerManager } from '../../services/banner';

export type DialogOperationCallback<TParams = void> = (
  ids: string[],
  params: TParams,
  bannerManager: IsolatedBannerManager,
  isCurrent: () => boolean,
) => { loading: Signal<boolean>; success: Signal<boolean>; error?: Signal<unknown> } | void;

export function createDialogOperation<TParams = void, TExtra = void>(
  callback: DialogOperationCallback<TParams>,
  getSelectedIds?: () => string[],
) {
  const show = signal(false);
  const loading = signal(false);
  let confirmationInFlight = false;
  let generation = 0;
  const initialData = signal<TExtra | undefined>(undefined);
  const injector = inject(Injector);
  const bannerManager = signal<IsolatedBannerManager>({} as IsolatedBannerManager);

  return {
    initiate(extra?: TExtra): void {
      if (getSelectedIds && getSelectedIds().length === 0) return;
      generation++;
      loading.set(false);
      initialData.set(extra);
      bannerManager.set(injector.get(Banner).createIsolated());
      show.set(true);
    },
    confirm(params: TParams): void {
      if (confirmationInFlight || (getSelectedIds && getSelectedIds().length === 0)) return;
      const ids = getSelectedIds ? getSelectedIds() : [];
      confirmationInFlight = true;

      const owner = generation;
      const isCurrent = () => generation === owner;

      let result: ReturnType<DialogOperationCallback<TParams>>;
      try {
        result = callback(ids, params, bannerManager(), isCurrent);
      } catch (error) {
        confirmationInFlight = false;
        throw error;
      }

      if (!result) {
        confirmationInFlight = false;
        return;
      }

      let observedLoading = false;
      const effectRef = effect(
        () => {
          const isLoading = result.loading();
          const isSuccess = result.success();
          const hasError = result.error?.() != null;
          if (isLoading) observedLoading = true;

          if (!isLoading && (observedLoading || isSuccess || hasError)) {
            confirmationInFlight = false;
            if (isCurrent()) {
              loading.set(false);
              if (isSuccess) {
                show.set(false);
                initialData.set(undefined);
              }
            }
            effectRef.destroy();
          } else if (isCurrent()) {
            loading.set(true);
          }
        },
        { injector },
      );
    },
    cancel(): void {
      generation++;
      loading.set(false);
      show.set(false);
      initialData.set(undefined);
    },
    loading: loading.asReadonly(),
    show: show.asReadonly(),
    initialData,
    bannerManager: bannerManager.asReadonly(),
  };
}
