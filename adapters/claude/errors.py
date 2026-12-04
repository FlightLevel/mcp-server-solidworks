"""Errors whose message must reach the model.

Since mcp 2.1 the SDK hides the text of any exception that is not a ToolError: the client sees only
"Error executing tool <name>". Every deliberate failure therefore derives from ToolError.
"""
from mcp.server.mcpserver.exceptions import ToolError


class ToolFailure(ToolError, RuntimeError):
    """A failed operation. Still a RuntimeError, which batch tools catch to report per item."""
