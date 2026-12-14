# Builds hyperward-agent as a static, stripped binary.
#   make            -> hyperward-agent (static, stripped)
#   make check      -> build, then run the protocol tests (python3, AF_VSOCK loopback; needs a vsock-capable kernel)
#   make asan       -> hyperward-agent-asan (AddressSanitizer + UBSan, dynamic, -O1 -g) and run the protocol tests under it
#   make fuzz       -> the same asan binary, then tests/fuzz_agent.py (HW_FUZZ_ITERATIONS, HW_FUZZ_SEED; see README.md)
#   make install    -> DESTDIR/PREFIX install of the binary and the systemd unit (install.sh does a full guest install)
# CC=musl-gcc make   gives a musl-linked static binary where glibc's static libc is not installed.

CC      ?= gcc
CFLAGS  ?= -O2
WARN     = -Wall -Wextra -Werror
HARDEN   = -fstack-protector-strong -D_FORTIFY_SOURCE=2 -fno-strict-overflow
LDFLAGS += -static -Wl,-z,relro,-z,now,-z,noexecstack
PREFIX  ?= /usr/local

hyperward-agent: hyperward-agent.c
	$(CC) $(CFLAGS) $(WARN) $(HARDEN) $(LDFLAGS) -o $@ $<
	strip --strip-all $@

check: hyperward-agent
	HW_AGENT=$(CURDIR)/hyperward-agent python3 tests/test_agent.py

install: hyperward-agent
	install -D -m 0755 hyperward-agent $(DESTDIR)$(PREFIX)/bin/hyperward-agent
	install -D -m 0644 hyperward-agent.service $(DESTDIR)/etc/systemd/system/hyperward-agent.service

# Sanitizer build: not static (the sanitizer runtimes need the dynamic loader), so no -static and no strip.
# HW_SANITIZE makes the connection process leave through exit() so LeakSanitizer gets to run.
SANFLAGS = -O1 -g -fno-omit-frame-pointer -fsanitize=address,undefined -fno-sanitize-recover=undefined -DHW_SANITIZE
SANENV   = ASAN_OPTIONS=detect_leaks=1:abort_on_error=0:exitcode=99 UBSAN_OPTIONS=print_stacktrace=1:halt_on_error=1

hyperward-agent-asan: hyperward-agent.c
	$(CC) $(SANFLAGS) $(WARN) -D_FORTIFY_SOURCE=2 -o $@ $<

asan: hyperward-agent-asan
	$(SANENV) HW_AGENT=$(CURDIR)/hyperward-agent-asan python3 tests/test_agent.py

fuzz: hyperward-agent-asan
	$(SANENV) HW_AGENT=$(CURDIR)/hyperward-agent-asan python3 tests/fuzz_agent.py

clean:
	rm -f hyperward-agent hyperward-agent-asan

.PHONY: check asan fuzz install clean
