FROM mcr.microsoft.com/azurelinux/base/nodejs:24

ENV LANG=C.UTF-8
ENV LC_ALL=C.UTF-8

RUN tdnf install -y shadow-utils \
    && groupadd --gid 10001 appuser \
    && useradd --uid 10001 --gid 10001 --create-home --shell /sbin/nologin appuser \
    && tdnf clean all

WORKDIR /app

RUN chown appuser:appuser /app

COPY --chown=appuser:appuser . .

USER appuser

ARG NPM_REGISTRY=https://registry.npmjs.org/
RUN npm ci --omit=dev --registry="$NPM_REGISTRY"

CMD [ "npm", "run", "start" ]