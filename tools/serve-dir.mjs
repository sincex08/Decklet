// Minimal static file server for local testing of the plugin update feed.
//
//   node tools/serve-dir.mjs <directory> [port] [host]
//
// Serves <directory> on http://host:port/ with no caching, so a rebuilt index.json is
// picked up immediately. Pair with:
//   .\build-plugins.ps1 -ReleaseBaseUrl http://127.0.0.1:8765
//   $env:DECKLET_PLUGIN_INDEX_URL = 'http://127.0.0.1:8765/index.json'
import { createServer } from 'node:http';
import { readFile } from 'node:fs/promises';
import { extname, join, normalize, resolve } from 'node:path';

const root = resolve(process.argv[2] ?? '.');
const port = Number(process.argv[3] ?? 8765);
const host = process.argv[4] ?? '127.0.0.1';

const types = {
  '.json': 'application/json; charset=utf-8',
  '.zip': 'application/zip',
  '.txt': 'text/plain; charset=utf-8',
  '.html': 'text/html; charset=utf-8',
};

createServer(async (req, res) => {
  const urlPath = decodeURIComponent(new URL(req.url, 'http://x').pathname);
  const filePath = normalize(join(root, urlPath));
  if (!filePath.startsWith(root)) {
    res.writeHead(403).end();
    return;
  }
  try {
    const body = await readFile(filePath);
    res.writeHead(200, {
      'Content-Type': types[extname(filePath).toLowerCase()] ?? 'application/octet-stream',
      'Content-Length': body.length,
      'Cache-Control': 'no-store',
    });
    res.end(req.method === 'HEAD' ? undefined : body);
    console.log(`${new Date().toISOString()} 200 ${urlPath} (${body.length} bytes)`);
  } catch {
    res.writeHead(404).end();
    console.log(`${new Date().toISOString()} 404 ${urlPath}`);
  }
}).listen(port, host, () => {
  console.log(`serving ${root} at http://${host}:${port}/`);
});
