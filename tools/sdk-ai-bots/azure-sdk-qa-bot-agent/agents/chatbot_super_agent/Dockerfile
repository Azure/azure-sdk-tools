FROM mcr.microsoft.com/azurelinux/base/python:3.12

WORKDIR /app

ENV PYTHONUNBUFFERED=1
ENV OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT=false

RUN tdnf install -y ca-certificates \
    && tdnf clean all

ARG AGENT_DIR=agents/chatbot_super_agent
COPY ${AGENT_DIR}/requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt

COPY ${AGENT_DIR}/instruction.md .
COPY ${AGENT_DIR}/main.py .

EXPOSE 8088

CMD ["python3", "-u", "main.py"]
