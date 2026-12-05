import { createAdapter as createTauriAdapter } from './linux-tauri.ts';
import type { ClientAdapter } from './types.ts';

export async function createAdapter(): Promise<ClientAdapter> {
  if (process.platform !== 'win32') {
    throw new Error('The Windows Tauri adapter requires Windows.');
  }
  return createTauriAdapter();
}
