// Read-only static server for the repository on a free port of 127.0.0.1, for the screenshots and the page checks.
import { readFile } from 'node:fs/promises';
import { createServer } from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = fileURLToPath(new URL('../../', import.meta.url));
const TYPES = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.svg': 'image/svg+xml', '.jpg': 'image/jpeg' };

// Limited to the file types above.
async function serve(req, res) {
  try {
    const file = path.join(ROOT, decodeURIComponent(new URL(req.url, 'http://localhost').pathname));
    const type = TYPES[path.extname(file)];
    if (!type || !file.startsWith(ROOT)) { throw new Error('not served'); }
    const body = await readFile(file);
    res.writeHead(200, { 'Content-Type': type });
    res.end(body);
  } catch {
    res.writeHead(404);
    res.end();
  }
}

export async function startServer() {
  const server = createServer(serve);
  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  return { origin: `http://127.0.0.1:${server.address().port}`, close: () => server.close() };
}
