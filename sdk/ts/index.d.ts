export class WinCuaError extends Error {
  code: string;
  details: unknown;
  constructor(code: string, message: string, details?: unknown);
}

export interface WinCuaClientOptions {
  pluginRoot?: string;
  stateDir?: string;
  baseUrl?: string;
  token?: string;
  agentId?: string;
  sessionId?: string;
  autoStart?: boolean;
  timeoutMs?: number;
}

export interface DeclarativeStep {
  op: string;
  hwnd?: number;
  nodeId?: number;
  selector?: { role?: string; name?: string; nameContains?: string; automationId?: string; refresh?: boolean };
  [key: string]: unknown;
}

export class WinHandle {
  readonly client: WinCuaClient;
  readonly hwnd: number;
  constructor(client: WinCuaClient, hwnd: number);
  info(): Promise<Record<string, unknown>>;
  state(opts?: { diffOnly?: boolean; includeDialogs?: boolean; includeScreenshot?: boolean; maxDepth?: number; maxNodes?: number }): Promise<Record<string, unknown>>;
  tree(opts?: { maxDepth?: number; maxNodes?: number; interactiveOnly?: boolean }): Promise<Record<string, unknown>>;
  find(query?: { role?: string; name?: string; nameContains?: string; automationId?: string; refresh?: boolean }): Promise<Array<Record<string, unknown>>>;
  click(opts?: { nodeId?: number; x?: number; y?: number; button?: string; clicks?: number; mode?: string; force?: boolean }): Promise<Record<string, unknown>>;
  setValue(nodeId: number, text: string, verify?: boolean): Promise<Record<string, unknown>>;
  typeText(text: string, opts?: { nodeId?: number; clearFirst?: boolean; mode?: string }): Promise<Record<string, unknown>>;
  sendKeys(keys: string, nodeId?: number | null): Promise<Record<string, unknown>>;
  screenshot(opts?: { format?: "png" | "jpeg"; quality?: number; includeBase64?: boolean; annotate?: boolean }): Promise<Record<string, unknown>>;
  enterGhostMode(opts?: { alpha?: number; clickThrough?: boolean }): Promise<Record<string, unknown>>;
  exitGhostMode(): Promise<Record<string, unknown>>;
  waitVisualStable(opts?: { quietMs?: number; timeoutMs?: number }): Promise<Record<string, unknown>>;
}

export class WinCuaClient {
  readonly sessionId: string;
  constructor(opts?: WinCuaClientOptions);
  ensureReady(): Promise<void>;
  call<T = unknown>(method: string, params?: Record<string, unknown>, timeoutMs?: number | null): Promise<T>;
  withSession<T>(fn: (client: WinCuaClient) => Promise<T>, opts?: { hwnd?: number; leaseTtlMs?: number; final?: boolean }): Promise<T>;
  ping(): Promise<Record<string, unknown>>;
  status(): Promise<Record<string, unknown>>;
  doctor(): Promise<Record<string, unknown>>;
  desktopDigest(): Promise<Record<string, unknown>>;
  listWindows(filter?: { process?: string; titleContains?: string; includeMinimized?: boolean }): Promise<Array<Record<string, unknown>>>;
  findWindow(filter?: { process?: string; titleContains?: string }): Promise<WinHandle>;
  window(hwnd: number): WinHandle;
  runSteps(steps: DeclarativeStep[], opts?: { targetHwnd?: number; stopOnError?: boolean; final?: boolean; timeoutMs?: number }): Promise<Record<string, unknown>>;
  pruneCaptures(keep?: number, maxMB?: number): Promise<Record<string, unknown>>;
  restoreAllGhostWindows(): Promise<Record<string, unknown>>;
  pipShow(hwnd: number, opts?: { title?: string; zoom?: number }): Promise<Record<string, unknown>>;
  pipHide(): Promise<Record<string, unknown>>;
  pipStatus(): Promise<Record<string, unknown>>;
  oracleStatus(): Promise<Record<string, unknown>>;
  oracleReset(): Promise<Record<string, unknown>>;
  recipeStart(id: string, description?: string, process?: string | null): Promise<Record<string, unknown>>;
  recipeStop(save?: boolean): Promise<Record<string, unknown>>;
  recipeList(): Promise<Record<string, unknown>>;
  recipeRun(id: string, vars?: Record<string, string>, opts?: { hwnd?: number | null }): Promise<Record<string, unknown>>;
  recipeDelete(id: string): Promise<Record<string, unknown>>;
  act(hwnd: number, opts?: { op?: string; role?: string; name?: string; automationId?: string; text?: string; verifyEffect?: boolean; selfHeal?: boolean; settleMs?: number; returnDiff?: boolean }): Promise<Record<string, unknown>>;
}
