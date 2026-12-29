FROM mcr.microsoft.com/azurelinux/base/python:3.12

WORKDIR /app

ENV PYTHONUNBUFFERED=1
ENV ENABLE_INSTRUMENTATION=true
ENV OTEL_EXPERIMENTAL_RESOURCE_DETECTORS=otel
ARG AZSDK_CLI_VERSION=0.6.49
ARG AZSDK_CLI_SHA256=8e73a794bec0962beda908c3e5815dd20eee7c6735b401f9a031074dedfc1c15
ARG NODE_VERSION=22.12.0
ARG NODE_SHA256=22982235e1b71fa8850f82edd09cdae7e3f32df1764a9ec298c72d25ef2c164f
ARG ADO_MCP_VERSION=2.7.0

# Install Azure SDK CLI (azsdk) used by `azsdk mcp`.
# Node.js >=20.19 is required by yargs@18 (transitive dep of ADO MCP).
RUN tdnf install -y ca-certificates curl tar gzip icu git shadow-utils \
	&& groupadd --gid 10001 appuser \
	&& useradd --uid 10001 --gid 10001 --create-home --shell /sbin/nologin appuser \
	&& curl -fsSL -o /tmp/node.tar.xz "https://nodejs.org/dist/v${NODE_VERSION}/node-v${NODE_VERSION}-linux-x64.tar.xz" \
	&& echo "${NODE_SHA256}  /tmp/node.tar.xz" | sha256sum -c - \
	&& tar -xJf /tmp/node.tar.xz --strip-components=1 -C /usr/local \
	&& rm -f /tmp/node.tar.xz \
	&& npm install -g "@azure-devops/mcp@${ADO_MCP_VERSION}" \
	&& curl -fsSL -o /tmp/azsdk.tar.gz "https://github.com/Azure/azure-sdk-tools/releases/download/azsdk_${AZSDK_CLI_VERSION}/Azure.Sdk.Tools.Cli-standalone-linux-x64.tar.gz" \
	&& echo "${AZSDK_CLI_SHA256}  /tmp/azsdk.tar.gz" | sha256sum -c - \
	&& mkdir -p /opt/azsdk \
	&& tar -xzf /tmp/azsdk.tar.gz -C /opt/azsdk \
	&& AZSDK_BIN="$(find /opt/azsdk -maxdepth 3 -type f -name azsdk | head -n 1)" \
	&& test -n "$AZSDK_BIN" \
	&& ln -sf "$AZSDK_BIN" /usr/local/bin/azsdk \
	&& azsdk --version \
	&& rm -f /tmp/azsdk.tar.gz \
	&& tdnf clean all

# Install dependencies first (layer caching)
COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt

ENV HOME=/home/appuser
ENV XDG_CACHE_HOME=/home/appuser/.cache
ENV NPM_CONFIG_CACHE=/home/appuser/.npm
USER appuser
RUN mkdir -p "${XDG_CACHE_HOME}" "${NPM_CONFIG_CACHE}" \
	&& python3 -m copilot download-runtime

# Copy shared modules
COPY config/ ./config/
COPY middleware/ ./middleware/
COPY models/ ./models/
COPY prompts/ ./prompts/
COPY services/ ./services/
COPY skills/ ./skills/
COPY tools/ ./tools/
COPY utils/ ./utils/

# Copy the specific agent
ARG AGENT_DIR=agents/chat_agent
COPY ${AGENT_DIR}/ ./

EXPOSE 8088

# Foundry overrides HOME for the session volume; restore the non-root user's writable home.
CMD ["env", "HOME=/home/appuser", "XDG_CACHE_HOME=/home/appuser/.cache", "NPM_CONFIG_CACHE=/home/appuser/.npm", "python3", "-u", "init.py"]
