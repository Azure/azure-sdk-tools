// Mock attestation service used by the Azure Key Vault SDK live tests. See README.md for how it's deployed.
//
// App Service runs this file with `node -e "fetch(...).then(r => r.text()).then(eval)"`, so it must stay a
// single CommonJS script that only requires Node.js built-in modules.
const crypto = require("node:crypto");
const http = require("node:http");
const { promisify } = require("node:util");

const PORT = process.env.PORT || 5000;

const base64url = (value) => Buffer.from(value).toString("base64url");
const generateKeyPair = promisify(crypto.generateKeyPair);

// Key used to sign the test tokens, generated every time the service starts.
const { publicKey, privateKey } = crypto.generateKeyPairSync("rsa", { modulusLength: 2048 });
const signingJwk = publicKey.export({ format: "jwk" });
// RFC 7638 thumbprint of the key.
const signingKeyId = base64url(
  crypto
    .createHash("sha256")
    .update(JSON.stringify({ e: signingJwk.e, kty: signingJwk.kty, n: signingJwk.n }))
    .digest(),
);
const jwks = { keys: [{ ...signingJwk, kid: signingKeyId }] };

function createJwt(header, payload) {
  const signingInput = `${base64url(JSON.stringify(header))}.${base64url(JSON.stringify(payload))}`;
  const signature = crypto.sign("RSA-SHA256", Buffer.from(signingInput), privateKey);

  return `${signingInput}.${base64url(signature)}`;
}

function sendJson(res, statusCode, data) {
  res.writeHead(statusCode, { "Content-Type": "application/json" });
  res.end(JSON.stringify(data));
}

async function generateTestToken(baseUrl) {
  // Key Vault wraps the released key with this key. Tests don't decrypt the result, so the private key is discarded.
  // Generate it asynchronously so it doesn't block the requests Key Vault makes to verify tokens.
  const releaseKey = (await generateKeyPair("rsa", { modulusLength: 2048 })).publicKey.export({ format: "jwk" });
  const now = Math.floor(Date.now() / 1000);

  return createJwt(
    { alg: "RS256", typ: "JWT", jku: `${baseUrl}/keys`, kid: signingKeyId },
    {
      iss: `${baseUrl}/`,
      iat: now,
      exp: now + 7 * 24 * 60 * 60,
      // The release policies used by the tests require this claim.
      "sdk-test": true,
      "x-ms-inittime": {},
      "x-ms-runtime": { keys: [{ ...releaseKey, use: "enc", kid: "fake-release-key" }] },
    },
  );
}

const server = http.createServer(async (req, res) => {
  const baseUrl = `https://${req.headers.host || `localhost:${PORT}`}`;

  if (req.method !== "GET") {
    sendJson(res, 404, { error: "Not found" });
    return;
  }

  if (req.url.startsWith("/.well-known/openid-configuration")) {
    sendJson(res, 200, { jwks_uri: `${baseUrl}/keys` });
    return;
  }

  if (req.url.startsWith("/keys")) {
    sendJson(res, 200, jwks);
    return;
  }

  if (req.url.startsWith("/generate-test-token")) {
    try {
      sendJson(res, 200, { token: await generateTestToken(baseUrl) });
    } catch (error) {
      console.error("Error generating token:", error);
      sendJson(res, 500, { error: "Internal server error" });
    }
    return;
  }

  sendJson(res, 404, { error: "Not found" });
});

server.listen(PORT, () => console.log(`Server listening on port ${PORT}`));
