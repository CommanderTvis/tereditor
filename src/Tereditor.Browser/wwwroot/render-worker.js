const ready = Promise.all([import('./vendor/merman_wasm.js'), import('./pdf.js')]).then(async ([mermaid, pdf]) => {
  // Merman 0.11's module has no default location for its WebAssembly; it sits beside the module in vendor/.
  await mermaid.default({ module_or_path: new URL('./vendor/merman_wasm_bg.wasm', self.location.href) });
  return { mermaid, pdf };
});
onmessage = async ({ data: { id, kind, args } }) => {
  try {
    const { mermaid, pdf } = await ready;
    const result = kind === 'mermaid' ? mermaid.renderSvg(...args)
      : kind === 'pdf-read' ? pdf.readPdf(...args) : pdf.renderPdf(...args);
    postMessage({ id, result });
  } catch (error) { postMessage({ id, error: error.message ?? String(error) }); }
};
