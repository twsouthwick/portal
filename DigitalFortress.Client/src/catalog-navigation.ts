export type CatalogStep = 'appChooser' | 'settings' | 'category' | 'details' | 'address';

export interface CatalogStepState {
  step: CatalogStep;
  depth: number;
  category: string | null;
  siteId: string | null;
}

export type ClientHistoryState = Partial<CatalogStepState> & { tabOverview?: string } | null;

export function createCatalogNavigation(history: History, tabOverviewId: () => string) {
  let depth = 0;
  let ignoredPops = 0;

  return {
    push(state: Omit<CatalogStepState, 'depth'>) {
      depth++;
      history.pushState({ ...state, depth }, '');
    },
    discard(targetDepth: number) {
      if (depth <= targetDepth) return;
      const overviewEntry = history.state?.tabOverview === tabOverviewId() ? 1 : 0;
      const delta = targetDepth - depth - overviewEntry;
      depth = targetDepth;
      ignoredPops++;
      history.go(delta);
    },
    consumePop(state: unknown): { ignored: boolean; state: ClientHistoryState } {
      if (ignoredPops > 0) {
        ignoredPops--;
        return { ignored: true, state: null };
      }
      const current = state && typeof state === 'object' ? state as ClientHistoryState : null;
      depth = typeof current?.depth === 'number' ? current.depth : 0;
      return { ignored: false, state: current };
    },
    get depth() {
      return depth;
    },
  };
}
