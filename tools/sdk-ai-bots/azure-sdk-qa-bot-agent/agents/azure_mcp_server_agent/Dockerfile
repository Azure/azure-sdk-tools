FROM mcr.microsoft.com/azurelinux/base/python:3.12

WORKDIR /app

ENV PYTHONUNBUFFERED=1
ENV ENABLE_INSTRUMENTATION=true
ENV OTEL_EXPERIMENTAL_RESOURCE_DETECTORS=otel

RUN tdnf install -y ca-certificates git shadow-utils \
	&& groupadd --gid 10001 appuser \
	&& useradd --uid 10001 --gid 10001 --create-home --shell /sbin/nologin appuser \
	&& tdnf clean all

COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt

COPY config/ ./config/
COPY models/ ./models/
COPY prompts/ ./prompts/
COPY services/ ./services/
COPY skills/ ./skills/
COPY tools/ ./tools/
COPY utils/ ./utils/

ARG AGENT_DIR=agents/azure_mcp_server_agent
COPY ${AGENT_DIR}/ ./

# agent-framework-foundry-hosting writes checkpoints and approvals under / when hosted.
RUN mkdir -p /.checkpoints /.function_approvals \
	&& chown -R appuser:appuser /app /.checkpoints /.function_approvals

USER appuser

EXPOSE 8088

CMD ["python3", "-u", "init.py"]
