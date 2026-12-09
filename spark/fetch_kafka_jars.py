"""Завантаження Kafka-конектора Apache Spark 3.5.5 (Scala 2.12) під час збирання образу Docker."""

import pyspark
from pyspark.sql import SparkSession

SCALA = "2.12"  # PySpark 3.5.5 зібрано на Scala 2.12
package = f"org.apache.spark:spark-sql-kafka-0-10_{SCALA}:{pyspark.__version__}"

spark = (
    SparkSession.builder.master("local[1]")
    .appName("fetch-kafka-jars")
    .config("spark.jars.packages", package)
    .config("spark.jars.ivy", "/tmp/ivy")
    .getOrCreate()
)
spark.stop()
print(f"fetched {package}")
