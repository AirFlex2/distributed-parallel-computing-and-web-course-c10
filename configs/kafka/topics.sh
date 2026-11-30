#!/bin/sh
set -e

BOOTSTRAP="${BOOTSTRAP:-broker:9092}"
TOPIC="${KAFKA_DOMAIN_EVENTS_TOPIC:-domain-events}"
PARTITIONS="${KAFKA_DOMAIN_EVENTS_PARTITIONS:-3}"

echo "Waiting for Kafka broker at ${BOOTSTRAP}..."
/opt/kafka/bin/kafka-topics.sh --bootstrap-server "${BOOTSTRAP}" --list >/dev/null 2>&1

echo "Creating topic ${TOPIC} with ${PARTITIONS} partitions (if not exists)..."
/opt/kafka/bin/kafka-topics.sh \
  --bootstrap-server "${BOOTSTRAP}" \
  --create \
  --if-not-exists \
  --topic "${TOPIC}" \
  --partitions "${PARTITIONS}" \
  --replication-factor 1

/opt/kafka/bin/kafka-topics.sh --bootstrap-server "${BOOTSTRAP}" --describe --topic "${TOPIC}"
