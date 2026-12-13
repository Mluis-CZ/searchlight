import { defineConfig } from 'vite';

// Built output goes straight into the app (committed) so dotnet build needs no Node.
// Keep dots out of worker and chunk names: the app's resource indexer reads the ".worker-HASH" in
// "x.worker-HASH.js" as a resource qualifier and warns (PRI249).
export default defineConfig({
  base: './',
  build: {
    outDir: '../src/Searchlight.App/Viewer',
    emptyOutDir: true,
    target: 'es2022',
    chunkSizeWarningLimit: 6000,
    assetsInlineLimit: 0,
  },
  worker: { format: 'es' },
  server: { port: 5173, strictPort: true },
});
