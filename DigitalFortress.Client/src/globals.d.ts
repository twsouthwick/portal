interface TauriEvent<T> {
  payload: T;
}

interface Window {
  __TAURI__?: {
    core: {
      invoke<T = unknown>(command: string, args?: Record<string, unknown>): Promise<T>;
    };
    event: {
      listen<T = unknown>(name: string, handler: (event: TauriEvent<T>) => void): Promise<() => void>;
    };
  };
  digitalFortressApp: {
    showDigitalFortress(origin: string, options?: { autoSignIn?: boolean }): Promise<void>;
  };
  digitalFortressOnboarding: {
    leave(): boolean;
  };
}
