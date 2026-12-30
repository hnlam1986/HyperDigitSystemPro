# MOD-02 OCR, Split & PDF/A-2b MRC Worker — Air-Gapped LAN Offline Image
# Build online/staging once, export with `docker save` + `sha256sum`, then `docker load -i` on Ubuntu Server LTS.

FROM python:3.11-slim-bookworm AS base

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    PIP_NO_CACHE_DIR=1 \
    TZ=Asia/Ho_Chi_Minh \
    NVME_TMP_DIR=/var/tmp/ocr-nvme \
    MODELS_DIR=/opt/mod02/models \
    UNICODE_FONT_PATH=/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf \
    VERAPDF_CLI_PATH=/opt/verapdf/verapdf

# System libraries for OpenCV, pikepdf/qpdf, Unicode fonts, and Java JRE for offline veraPDF CLI
RUN apt-get update && apt-get install -y --no-install-recommends \
        libgl1 \
        libglib2.0-0 \
        libsm6 \
        libxext6 \
        libxrender1 \
        fonts-dejavu-core \
        openjdk-17-jre-headless \
        ca-certificates \
        curl \
        unzip \
    && rm -rf /var/lib/apt/lists/*

# Install veraPDF CLI offline-ready bundle into /opt/verapdf
# In fully air-gapped builds, pass --build-arg VERAPDF_INSTALLER_TAR=offline/verapdf-greenfield.zip
ARG VERAPDF_VERSION=1.26.5
RUN mkdir -p /opt/verapdf && \
    curl -fsSL "https://software.verapdf.org/releases/1.26/verapdf-greenfield-${VERAPDF_VERSION}-installer.zip" -o /tmp/verapdf.zip && \
    unzip -q /tmp/verapdf.zip -d /tmp/verapdf-unzip && \
    printf '<AutomatedInstallation langpack="eng"><com.izforge.izpack.panels.htmlhello.HTMLHelloPanel id="welcome"/><com.izforge.izpack.panels.target.TargetPanel id="install_dir"><installpath>/opt/verapdf</installpath></com.izforge.izpack.panels.target.TargetPanel><com.izforge.izpack.panels.packs.PacksPanel id="sdk_pack_select"><pack name="veraPDF GUI" index="0" selected="false"/><pack name="veraPDF Mac and *nix Scripts" index="1" selected="true"/><pack name="veraPDF Batch files" index="2" selected="false"/><pack name="veraPDF Validation model" index="3" selected="true"/><pack name="veraPDF Documentation" index="4" selected="false"/><pack name="veraPDF Sample Plugins" index="5" selected="false"/></com.izforge.izpack.panels.packs.PacksPanel><com.izforge.izpack.panels.install.InstallPanel id="install"/><com.izforge.izpack.panels.finish.FinishPanel id="finish"/></AutomatedInstallation>' > /tmp/auto-install.xml && \
    java -jar /tmp/verapdf-unzip/verapdf-greenfield-*/verapdf-izpack-installer-*.jar /tmp/auto-install.xml && \
    rm -rf /tmp/verapdf.zip /tmp/verapdf-unzip /tmp/auto-install.xml && \
    ln -sf /opt/verapdf/verapdf /usr/local/bin/verapdf

WORKDIR /app

COPY pyproject.toml requirements.txt ./
RUN pip install --no-cache-dir -r requirements.txt

COPY src ./src
RUN pip install --no-cache-dir --no-deps .

# Non-root runtime user & writable NVMe scratch directory
RUN useradd -m -u 10001 mod02 && \
    mkdir -p /var/tmp/ocr-nvme /opt/mod02/models && \
    chown -R mod02:mod02 /app /var/tmp/ocr-nvme /opt/mod02/models

USER mod02

HEALTHCHECK --interval=15s --timeout=5s --start-period=20s --retries=3 \
    CMD python -c "import os, redis; r = redis.Redis(host=os.getenv('REDIS_HOST','localhost'), port=int(os.getenv('REDIS_PORT','6379')), password=os.getenv('REDIS_PASSWORD') or None, db=int(os.getenv('REDIS_DB','0'))); assert r.exists(f\"mod02:worker:{os.getenv('NODE_ID','ocr-node-01')}:heartbeat\")"

ENTRYPOINT ["mod02-worker"]

