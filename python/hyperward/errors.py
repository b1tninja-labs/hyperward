"""Error codes shared with the C# core (keep in sync with HyperWard.Core.ErrorCode)."""

from __future__ import annotations

import enum


class ErrorCode(enum.IntEnum):
    OK = 0
    INVALID_ARGUMENT = 1
    NOT_FOUND = 2
    POLICY_DENIED = 3
    ACCESS_DENIED = 4
    BACKEND_FAILURE = 5
    NOT_IMPLEMENTED = 6
    TIMEOUT = 7
    DISCONNECTED = 8
    INVALID_STATE = 9
    ALREADY_EXISTS = 10
    APPROVAL_REQUIRED = 11
    CANCELLED = 12
    INTERNAL = 99

    @classmethod
    def from_value(cls, value: int) -> ErrorCode:
        try:
            return cls(value)
        except ValueError:
            return cls.INTERNAL


class HyperWardError(Exception):
    """Raised when a native call returns a non-zero code."""

    def __init__(
        self, code: ErrorCode, message: str, approval_id: str | None = None
    ) -> None:
        super().__init__(f"{code.name}: {message}" if message else code.name)
        self.code = code
        self.message = message
        # Set only with APPROVAL_REQUIRED (broker mode): the id an operator approves with `hyperward-broker --approve`.
        self.approval_id = approval_id
