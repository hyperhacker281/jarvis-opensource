# Jarvis "ears": offline speech-to-text (Whisper base.en / small.en / large-v3-turbo via faster-whisper, int8 on CPU).
FROM python:3.13-slim-trixie
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg curl && rm -rf /var/lib/apt/lists/*
RUN pip install --no-cache-dir faster-whisper==1.2.1 ctranslate2==4.9.0 fastapi==0.163.2 uvicorn==0.54.0 python-multipart==0.0.34 kokoro-onnx==0.6.1 soundfile==0.14.0 sherpa-onnx==2.0.1 sherpa-onnx-core==2.0.1
# Jarvis' voice: Kokoro (same files as Encore's DJ voice), checked by SHA-256
RUN mkdir -p /srv/voices && cd /srv/voices \
 && curl -fsSL -O https://github.com/thewh1teagle/kokoro-onnx/releases/download/model-files-v1.0/kokoro-v1.0.int8.onnx \
 && curl -fsSL -O https://github.com/thewh1teagle/kokoro-onnx/releases/download/model-files-v1.0/voices-v1.0.bin \
 && echo "6e742170d309016e5891a994e1ce1559c702a2ccd0075e67ef7157974f6406cb  kokoro-v1.0.int8.onnx" | sha256sum -c - \
 && echo "bca610b8308e8d99f32e6fe4197e7ec01679264efed0cac9140fe9c29f1fbf7d  voices-v1.0.bin" | sha256sum -c - \
 && curl -fsSL -o speaker.onnx https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/wespeaker_en_voxceleb_resnet34_LM.onnx \
 && echo "e9848563da86f263117134dfd7ad63c92355b37de492b55e325400c9d9c39012  speaker.onnx" | sha256sum -c -
WORKDIR /srv
COPY ears.py /srv/ears.py
ENV HF_HOME=/models PYTHONUNBUFFERED=1 OMP_NUM_THREADS=4
EXPOSE 9000
HEALTHCHECK --interval=30s --timeout=5s --start-period=600s CMD curl -fsS http://127.0.0.1:9000/healthz >/dev/null || exit 1
CMD ["uvicorn", "ears:app", "--host", "0.0.0.0", "--port", "9000"]
