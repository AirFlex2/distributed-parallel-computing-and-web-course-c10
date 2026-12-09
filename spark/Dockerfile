FROM python:3.12-slim-bookworm

RUN apt-get update \
 && apt-get install -y --no-install-recommends openjdk-17-jre-headless procps curl \
 && ln -s "$(dirname "$(dirname "$(readlink -f /usr/bin/java)")")" /opt/java \
 && rm -rf /var/lib/apt/lists/*

ENV PYTHONUNBUFFERED=1 \
    JAVA_HOME=/opt/java \
    SPARK_HOME=/usr/local/lib/python3.12/site-packages/pyspark \
    PYSPARK_PYTHON=/usr/local/bin/python \
    PYSPARK_DRIVER_PYTHON=/usr/local/bin/python
ENV PATH="$SPARK_HOME/bin:$PATH"

COPY spark/requirements.txt /build/requirements.txt
RUN pip install --no-cache-dir -r /build/requirements.txt

COPY spark/fetch_kafka_jars.py /build/fetch_kafka_jars.py
RUN python /build/fetch_kafka_jars.py && cp /tmp/ivy/jars/*.jar "$SPARK_HOME/jars/" && rm -rf /tmp/ivy

COPY spark/runner.py /runner/runner.py
COPY spark/reference_calc.py /runner/reference_calc.py
COPY spark/jobs/ /jobs/
COPY tools/generate_parquet.py /tools/generate_parquet.py
COPY tools/spark_stages.py /tools/spark_stages.py

WORKDIR /jobs
RUN mkdir -p /data/spark-events /data/reports /data/datasets /data/checkpoints /faults
