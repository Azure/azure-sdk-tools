FROM mcr.microsoft.com/azurelinux/base/python:3.12

WORKDIR /app

ENV PYTHONUNBUFFERED=1
ENV OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT=false

RUN tdnf install -y ca-certificates \
    && tdnf clean all

COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt

ARG AGENT_DIR=agents/chatbot_super_agent
COPY ${AGENT_DIR}/instruction.md ${AGENT_DIR}/init.py ${AGENT_DIR}/evolution_tool.py ./

EXPOSE 8088

CMD ["python3", "-u", "init.py"]
