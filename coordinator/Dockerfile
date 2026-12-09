FROM python:3.12-slim
ENV PYTHONUNBUFFERED=1

WORKDIR /coordinator

COPY *.py ./

RUN mkdir -p /faults

CMD ["python", "main.py"]
