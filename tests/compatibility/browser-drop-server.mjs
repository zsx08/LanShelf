import { createServer } from "node:http";
import { readFile } from "node:fs/promises";

const html = await readFile(new URL("./browser-drop.html", import.meta.url));
const sampleHash = "B69E6D8D663B68AE12E1D0FEA3D5C588D5169F42DE49A67521F376DFC4D76D70";
const server = createServer(async (request, response) => {
  if (request.method === "GET" && request.url === "/") {
    response.writeHead(200, { "Content-Type": "text/html; charset=utf-8" });
    response.end(html);
    return;
  }
  if (request.method !== "POST" || request.url !== "/result" ||
      request.headers.origin !== `http://127.0.0.1:${server.address().port}`) {
    response.writeHead(404).end();
    return;
  }
  try {
    let body = "";
    for await (const chunk of request) {
      body += chunk;
      if (body.length > 4096) {
        response.writeHead(413).end();
        return;
      }
    }
    const file = JSON.parse(body);
    if (file.name !== "fixture.bin" || file.size !== 197031 || file.sha256 !== sampleHash) {
      response.writeHead(422).end();
      return;
    }
    response.writeHead(204).end();
    console.log(`PASS browser read fixture.bin (197031 bytes) SHA-256 ${sampleHash}`);
    server.close();
  } catch {
    response.writeHead(400).end();
  }
});

const timeout = setTimeout(() => server.close(), 180_000);
server.on("close", () => clearTimeout(timeout));
server.listen(0, "127.0.0.1", () => console.log(`http://127.0.0.1:${server.address().port}/`));
