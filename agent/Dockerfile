FROM python:3.11-slim

WORKDIR /app

# Install dependencies
COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt

# Copy agent source
COPY *.py ./

# DICOM port
EXPOSE 11112

# Durable staging queue and quarantine
VOLUME ["/data/staging", "/data/quarantine"]

ENV STAGING_PATH=/data/staging
ENV QUARANTINE_PATH=/data/quarantine

CMD ["python", "agent.py"]
