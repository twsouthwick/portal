export interface VisibilityQuery {
  role?: string;
  text: string;
}

export interface ClientAdapter {
  launch(): Promise<void>;
  isVisible(query: VisibilityQuery): Promise<boolean>;
  evaluate(expression: string): Promise<unknown>;
  homeNetworkStatus?(homeNetworkCidrs: string[]): Promise<unknown>;
  captureScreenshot(file: string): Promise<void>;
  diagnostics(): Promise<string>;
  cleanup(): Promise<void>;
}
