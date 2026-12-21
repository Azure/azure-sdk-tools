FROM mcr.microsoft.com/azurelinux/base/python:3.12

WORKDIR /app
ENV PYTHONUNBUFFERED=1
ENV ENABLE_INSTRUMENTATION=true

COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt

COPY config/ ./config/
COPY middleware/ ./middleware/
COPY models/ ./models/
COPY prompts/ ./prompts/
COPY services/ ./services/
COPY skills/ ./skills/
COPY tools/ ./tools/
COPY utils/ ./utils/
COPY agents/chatbot_evaluation_agent/ ./agents/chatbot_evaluation_agent/

EXPOSE 8088
CMD ["python3", "-m", "agents.chatbot_evaluation_agent.init"]
