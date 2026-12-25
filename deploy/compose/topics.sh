#!/bin/bash
set -euo pipefail
for owner in identity catalog ordering inventory payment kitchen store customer promotion notification reporting; do
  for kind in events commands; do
    /opt/kafka/bin/kafka-topics.sh --bootstrap-server kafka:9092 --create --if-not-exists \
      --topic "pizza.${owner}.${kind}.v1" --partitions 3 --replication-factor 1 \
      --config retention.ms=604800000 --config cleanup.policy=delete
  done
done
# Group convention: pizza.<environment>.<owner>.<role>.v1; replicas share a role's group.
# PLAINTEXT is local-only. Production grants a principal access only to its owned/output
# topics and subscribed input topics; operators receive separate audited replay access.
