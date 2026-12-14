"""A VM's screen thumbnail.

Needs the read tier on the VM. The image shows what the guest's screen shows, which can be anything, so it is data: it is
decoded as pixels and nothing in it is an instruction. The host limits the size (at most 640 by 480 pixels, at most 1 MiB as
a PNG); this module checks the reply again before returning it.
"""

from __future__ import annotations

import binascii
import uuid

from ._native import NativeLibrary, load
from .errors import ErrorCode, HyperWardError
from .models import Thumbnail
from .power import resolve

MAX_WIDTH = 640
MAX_HEIGHT = 480
MAX_PNG_BYTES = 1024 * 1024
_PNG_SIGNATURE = b"\x89PNG\r\n\x1a\n"


def get_thumbnail(
    vm: str | uuid.UUID,
    width: int | None = None,
    height: int | None = None,
    *,
    lib: NativeLibrary | None = None,
) -> Thumbnail:
    """A PNG of a VM's screen. width and height default to 320 by 240 and are at most 640 by 480.

    Raises HyperWardError: POLICY_DENIED without the read tier on the VM, INVALID_ARGUMENT for a size
    outside the limits, NOT_FOUND, BACKEND_FAILURE if Hyper-V returns no usable image.
    """
    for name, value, cap in (
        ("width", width, MAX_WIDTH),
        ("height", height, MAX_HEIGHT),
    ):
        if value is not None and not 1 <= value <= cap:
            raise HyperWardError(
                ErrorCode.INVALID_ARGUMENT, f"A thumbnail {name} is 1 to {cap} pixels."
            )
    lib = lib or load()
    thumbnail = Thumbnail.from_json(
        lib.vm_thumbnail(str(resolve(vm, lib)), width or 0, height or 0)
    )
    try:
        png = thumbnail.png()
    except (binascii.Error, ValueError):
        png = b""
    if (
        thumbnail.format != "png"
        or not png.startswith(_PNG_SIGNATURE)
        or len(png) > MAX_PNG_BYTES
        or not 1 <= thumbnail.width <= MAX_WIDTH
        or not 1 <= thumbnail.height <= MAX_HEIGHT
    ):
        raise HyperWardError(
            ErrorCode.BACKEND_FAILURE,
            "The host returned a thumbnail that is not a PNG within the size limits.",
        )
    return thumbnail
