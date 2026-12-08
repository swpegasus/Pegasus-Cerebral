"""Pinned stock sequence parity and bounded single-criterion packet preparation."""
from __future__ import annotations

import hashlib
import json

MAXIMUM_INPUT = 512
HEAD_MAXIMUM = 256
ORDER = ["met", "gap", "insufficient_evidence"]
QUESTION = {
    "t": "choice",
    "ins": "Assess the explicit criterion using the recorded observations; absent criteria or decisive evidence mean insufficient_evidence.",
    "crit": {
        "met": "Recorded evidence supports the explicit criterion.",
        "gap": "Recorded evidence contradicts the explicit criterion.",
        "insufficient_evidence": "The criterion or decisive evidence is missing.",
    },
}
QUESTION_DEFINITION = json.dumps(QUESTION, ensure_ascii=False, separators=(",", ":"))
QUESTION_SHA256 = hashlib.sha256(QUESTION_DEFINITION.encode("utf-8")).hexdigest()
PUBLIC_QUESTIONS = {"criterion_status": {"type": QUESTION["t"], "instructions": QUESTION["ins"], "criteria": QUESTION["crit"]}}


class Rejected(ValueError):
    def __init__(self, code: str, context_tokens: int | None = None, input_tokens: int | None = None,
                 host_context_tokens: int | None = None):
        super().__init__(code)
        self.measurements = {}
        if context_tokens is not None:
            self.measurements["contextTokens"] = context_tokens
        if input_tokens is not None:
            self.measurements["inputTokens"] = input_tokens
        if host_context_tokens is not None:
            self.measurements["hostContextTokens"] = host_context_tokens


def strict_object(items: list[tuple[str, object]]) -> dict:
    result = {}
    for key, value in items:
        if key in result:
            raise Rejected("duplicate-json-field")
        result[key] = value
    return result


def strict_json(text: str) -> object:
    def invalid_constant(_value: str) -> None:
        raise Rejected("non-finite-json")
    try:
        return json.loads(text, object_pairs_hook=strict_object, parse_constant=invalid_constant)
    except (json.JSONDecodeError, RecursionError):
        raise Rejected("invalid-json") from None


def prepare(tok, state: str, host_context: str, render_options, build_sequence) -> dict:
    if not isinstance(state, str) or not isinstance(strict_json(state), dict):
        raise Rejected("state-must-be-object-json")
    if len(state.encode("utf-8")) > 32768:
        raise Rejected("state-byte-limit")
    if not isinstance(host_context, str) or not isinstance(strict_json(host_context), dict):
        raise Rejected("host-context-must-be-object-json")
    if len(host_context.encode("utf-8")) > 32768:
        raise Rejected("host-context-byte-limit")
    options = render_options(QUESTION)
    if list(QUESTION["crit"]) != ORDER or len(options) != 3:
        raise Rejected("option-order-mismatch")
    if not tok.mask_token or any(token is None for token in (tok.cls_token_id, tok.sep_token_id, tok.mask_token_id)):
        raise Rejected("missing-special-token")
    if any(tok.mask_token in text for text in [state, QUESTION["ins"], *options]):
        raise Rejected("literal-mask-marker")
    def tokens(text: str) -> list[int]:
        result = tok(text, add_special_tokens=False, truncation=False)["input_ids"]
        if not isinstance(result, list) or any(not isinstance(value, int) for value in result):
            raise Rejected("invalid-tokenizer-result")
        return result
    head = tokens("choice question: " + QUESTION["ins"])
    option_ids = [tokens(" " + option) for option in options]
    if any(len(option) > 48 for option in option_ids):
        raise Rejected("option-token-limit")
    option_budget = sum(1 + len(option) for option in option_ids)
    remaining_head = HEAD_MAXIMUM - option_budget
    if remaining_head < 16 or len(head) > max(8, remaining_head):
        raise Rejected("head-token-limit")
    state_ids = tokens(state)
    # The complete host envelope is measured and bound, but never passed to native prediction.
    # Its token stream and the encoded native question have independent limits.
    host_context_ids = tokens(host_context)
    count = 4 + len(head) + option_budget + len(state_ids)
    if len(host_context_ids) > MAXIMUM_INPUT:
        raise Rejected("host-context-token-limit", len(state_ids), count, len(host_context_ids))
    if count > MAXIMUM_INPUT:
        raise Rejected("input-token-limit", len(state_ids), count, len(host_context_ids))
    expected = [tok.cls_token_id, *head, tok.sep_token_id]
    markers = []
    for option in option_ids:
        markers.append(len(expected))
        expected.extend([tok.mask_token_id, *option])
    expected.extend([tok.sep_token_id, *state_ids, tok.sep_token_id])
    actual_ids, actual_markers = build_sequence(tok, state, QUESTION, max_len=MAXIMUM_INPUT,
                                               head_max_len=HEAD_MAXIMUM)
    if actual_ids != expected or actual_markers != markers or len(markers) != 3 or len(expected) != count:
        raise Rejected("stock-sequence-parity-mismatch")
    return {"stateSha256": hashlib.sha256(state.encode("utf-8")).hexdigest(),
            "hostContextSha256": hashlib.sha256(host_context.encode("utf-8")).hexdigest(),
            "questionSha256": QUESTION_SHA256,
            "encodedIdsSha256": hashlib.sha256(json.dumps(expected, separators=(",", ":")).encode("utf-8")).hexdigest(),
            "contextTokens": len(state_ids), "hostContextTokens": len(host_context_ids),
            "inputTokens": count, "headTokens": len(head), "markerPositions": markers}
