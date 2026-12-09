#!/bin/sh
set -e

BOOTSTRAP="${BOOTSTRAP:-broker:9092}"
TOPIC="${KAFKA_DOMAIN_EVENTS_TOPIC:-domain-events}"
PARTITIONS="${KAFKA_DOMAIN_EVENTS_PARTITIONS:-3}"
NOTIFICATIONS_TOPIC="${KAFKA_NOTIFICATIONS_TOPIC:-notifications}"
NOTIFICATIONS_PARTITIONS="${KAFKA_NOTIFICATIONS_PARTITIONS:-3}"
ENROLLMENTS_TOPIC="${KAFKA_ENROLLMENTS_TOPIC:-enrollments}"
ENROLLMENTS_PARTITIONS="${KAFKA_ENROLLMENTS_PARTITIONS:-3}"

echo "Waiting for Kafka broker at ${BOOTSTRAP}..."
/opt/kafka/bin/kafka-topics.sh --bootstrap-server "${BOOTSTRAP}" --list >/dev/null 2>&1

create_topic() {
  t_name="$1"
  t_parts="$2"
  echo "Creating topic ${t_name} with ${t_parts} partitions (if not exists)..."
  /opt/kafka/bin/kafka-topics.sh \
    --bootstrap-server "${BOOTSTRAP}" \
    --create \
    --if-not-exists \
    --topic "${t_name}" \
    --partitions "${t_parts}" \
    --replication-factor 1
}

create_topic "${TOPIC}" "${PARTITIONS}"
create_topic "${NOTIFICATIONS_TOPIC}" "${NOTIFICATIONS_PARTITIONS}"
create_topic "${ENROLLMENTS_TOPIC}" "${ENROLLMENTS_PARTITIONS}"

/opt/kafka/bin/kafka-topics.sh --bootstrap-server "${BOOTSTRAP}" --list
