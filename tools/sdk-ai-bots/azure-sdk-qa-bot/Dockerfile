FROM mcr.microsoft.com/azurelinux/base/nodejs:24.22.3-2-azl3.0.20261128

ENV LANG=C.UTF-8
ENV LC_ALL=C.UTF-8

RUN tdnf install -y shadow-utils \
    && groupadd --gid 10001 appuser \
    && useradd --uid 10001 --gid 10001 --create-home --shell /sbin/nologin appuser \
    && tdnf clean all

WORKDIR /app

COPY --chown=appuser:appuser . .

RUN npm ci --omit=dev \
    && chown -R appuser:appuser /app

USER appuser

CMD [ "npm", "run", "start" ]