# Test-only legacy server; source pinned independently of the local sibling checkout.
FROM ubuntu:20.04@sha256:8feb4d8ca5354def3d8fce243717141ce31e2c428701f6682bd2fafe15388214
ARG DEBIAN_FRONTEND=noninteractive
RUN apt-get update && apt-get install -y --no-install-recommends \
    ca-certificates curl cmake g++ make libboost-all-dev libsqlite3-dev \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /src
RUN curl -fsSL https://codeload.github.com/HalcyonGrid/whip-server/tar.gz/2b80d01b0029d93a4bfcc2fc2c0900002bedbfb3 \
    -o /tmp/source.tar.gz \
    && echo "8a54f6b901b78dc7f2e71cd1dd83d9e64bbcb7299978426da4a735e88e525e5b  /tmp/source.tar.gz" | sha256sum -c - \
    && tar xzf /tmp/source.tar.gz --strip-components=1 && rm /tmp/source.tar.gz
# Replace the retired Conan recipe with distribution-provided build dependencies.
RUN sed -i '/include(conanbuildinfo.cmake)/c\find_package(Boost REQUIRED COMPONENTS system thread filesystem program_options date_time regex)\nset(CONAN_LIBS ${Boost_LIBRARIES} sqlite3)' CMakeLists.txt \
    && sed -i '/conan_basic_setup()/d' CMakeLists.txt \
    && cmake -S . -B build -DCMAKE_BUILD_TYPE=Release \
    && cmake --build build -j2
WORKDIR /server
COPY whip.cfg ./whip.cfg
RUN mkdir assets && cp /src/build/whip ./whip
EXPOSE 32700
ENTRYPOINT ["./whip"]
