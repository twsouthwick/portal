import { defineConfig } from 'vite';

// @spec DELIVERY-001 DELIVERY-037
export default defineConfig(({ mode }) => {
  const development = mode === 'development';

  return {
    base: './',
    build: {
      target: 'es2020',
      outDir: 'wwwroot/dist',
      assetsInlineLimit: 0,
      cssCodeSplit: false,
      sourcemap: development,
      minify: !development,
      rolldownOptions: {
        input: 'ts/app.ts',
        preserveEntrySignatures: 'strict',
        output: {
          format: 'es',
          entryFileNames: 'app.js',
          assetFileNames: asset => asset.names.some(name => name.endsWith('.css'))
            ? 'app.css'
            : 'fonts/[name][extname]',
          minify: development ? false : { compress: { dropConsole: true } },
        },
      },
    },
  };
});
