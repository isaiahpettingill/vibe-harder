# Pikchr renderer

`pikchr.wasm` is built from `pikchr/pikchr.c` in the `pikchr-wasm@2.0.1` npm archive (source SHA-256 `38b828f9bb9f0313d02fb4dde5f36e5709b1aeb4fda0c5ef71e77925d853c00c`). It is built with Emscripten 6.0.0:

```sh
emcc pikchr.c -O2 --no-entry -s STANDALONE_WASM=1 \
  -s 'EXPORTED_FUNCTIONS=["_pikchr","_malloc","_free"]' \
  -s INITIAL_MEMORY=4194304 -s STACK_SIZE=262144 \
  -s ALLOW_MEMORY_GROWTH=0 -s ABORTING_MALLOC=0 -o pikchr.wasm
```

Pikchr is by D. Richard Hipp and is distributed under the Zero-Clause BSD license:

> Copyright (C) 2020-09-01 by D. Richard Hipp <drh@sqlite.org>
>
> Permission to use, copy, modify, and/or distribute this software for
> any purpose with or without fee is hereby granted.
