# Presidio Analyzer with Polish spaCy NLP model
# License note: pl_core_news_lg is licensed under CC BY-SA 4.0 (internal container exception per docs/spec.md).
FROM mcr.microsoft.com/presidio-analyzer:latest

USER root

# Install Polish spaCy model (pl_core_news_lg)
RUN pip install --no-cache-dir spacy && \
    python -m spacy download pl_core_news_lg

# Copy Polish NLP, analyzer, and recognizer registry configurations
COPY nlp-pl.yaml /usr/bin/app/conf/default.yaml
COPY analyzer-pl.yaml /usr/bin/app/conf/default_analyzer.yaml
COPY recognizers-pl.yaml /usr/bin/app/conf/default_recognizers.yaml

ENV NLP_CONF_FILE=/usr/bin/app/conf/default.yaml
ENV ANALYZER_CONF_FILE=/usr/bin/app/conf/default_analyzer.yaml
ENV RECOGNIZER_REGISTRY_CONF_FILE=/usr/bin/app/conf/default_recognizers.yaml
ENV PORT=3000

EXPOSE 3000

CMD ["python", "app.py"]
