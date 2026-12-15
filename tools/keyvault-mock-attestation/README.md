# Azure Key Vault Mock Attestation service

This folder contains the source code for the Azure Key Vault Mock Attestation service
which is used to run the Secure Key Release and secure key wrap/unwrap live tests for
Azure Key Vault Managed HSM.

Both features require a signed attestation token before Key Vault releases the key. In order
to simulate the attestation we created this mock service that can generate a fake key
for testing key release as well as provide endpoints for the Managed HSM to call out
when verifying the attestation token.

## Endpoints

- `GET /generate-test-token`: called by the test itself, it returns a signed token that
  can be passed to the Managed HSM when releasing or securely unwrapping the key. The token
  includes the `sdk-test: true` claim that the tests' release policies require.
- `GET /.well-known/openid-configuration`: the OIDC discovery document containing the
  `jwks_uri` as described in the [OIDC spec](https://openid.net/specs/openid-connect-discovery-1_0.html#ProviderMetadata).
  The service uses `/keys` as the `jwks_uri`.
- `GET /keys`: The `jwks_uri` points to this endpoint, and is used to get the public key of
  the attestation service in order to verify the attestation token.

## How the service is deployed

The service isn't published as a container image. Instead, the Key Vault test resources in
each language repo deploy a Linux App Service with the built-in Node.js runtime, which
downloads `server.js` from the `main` branch of this repo when it starts:

- `linuxFxVersion`: `NODE|24-lts`
- `appCommandLine`: `node -e "fetch(process.env.MOCK_ATTESTATION_SOURCE).then(r => r.text()).then(eval)"`
- `MOCK_ATTESTATION_SOURCE` app setting: the URL of `server.js`, set through the
  `attestationSource` template parameter. It defaults to
  `https://raw.githubusercontent.com/Azure/azure-sdk-tools/main/tools/keyvault-mock-attestation/server.js`.

Keep the site on its default `*.azurewebsites.net` host name. Key Vault only trusts attestation
issuers whose OpenID Connect metadata is served with a certificate rooted in DigiCert (see the
[token requirements](https://learn.microsoft.com/azure/key-vault/keys/policy-grammar#key-vault-and-managed-hsm-attestation-token-requirements)),
and the default App Service certificate chains to DigiCert Global Root G2.

> Note: The service is not intended to be used in production, it is only used for testing.

## Making changes

The Key Vault test resources in the Go, Java, JavaScript, .NET, and Python repos download
`server.js` straight from `main`, so a change reaches all of them as soon as it merges (GitHub
caches the file for up to 5 minutes). With that in mind:

- Don't move or rename `server.js`.
- Keep it a single CommonJS file that only requires Node.js built-in modules, since App Service
  runs it through `eval` and there's no `npm install` step.
- Keep the endpoints and token claims backward compatible.
- Before merging, deploy one language's Key Vault test resources with Managed HSM enabled and
  `attestationSource` pointing to the raw URL of `server.js` in your branch (for example,
  `-ArmTemplateParameters @{ enableHsm = $true; attestationSource = '<raw URL>' }`), then run
  the Secure Key Release live tests against it.

## Running locally

You can run the service locally with Node.js 18 or later:

```bash
node server.js
```

It listens on port 5000, or on the port set in the `PORT` environment variable.
