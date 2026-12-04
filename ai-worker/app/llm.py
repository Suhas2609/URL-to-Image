import os
from dotenv import load_dotenv
from langchain_core.language_models.chat_models import BaseChatModel
from langchain_google_genai import ChatGoogleGenerativeAI
from langchain_openai import ChatOpenAI

load_dotenv()

DEFAULT_OPENAI_MODEL = "gpt-4.1-mini"
DEFAULT_GOOGLE_MODEL = "gemini-3.5-flash-lite"


def build_chat_llm(temperature: float = 0.0) -> BaseChatModel:
    """Create the configured LangChain chat model at the requested temperature."""
    provider = os.getenv("LLM_PROVIDER", "google").strip().lower()
    model_override = os.getenv("LLM_MODEL", "").strip()

    if provider in ("google", "gemini", "google_genai"):
        api_key = os.getenv("GOOGLE_API_KEY", "").strip()
        if not api_key:
            raise RuntimeError("GOOGLE_API_KEY must be set when LLM_PROVIDER is configured for Google/Gemini.")
        return ChatGoogleGenerativeAI(
            model=model_override or DEFAULT_GOOGLE_MODEL,
            temperature=temperature,
            google_api_key=api_key,
        )

    if provider in ("openai", ""):
        api_key = os.getenv("OPENAI_API_KEY", "").strip()
        if not api_key:
            raise RuntimeError("OPENAI_API_KEY must be set when LLM_PROVIDER is configured for OpenAI.")
        return ChatOpenAI(
            model=model_override or DEFAULT_OPENAI_MODEL,
            temperature=temperature,
            api_key=api_key,
        )

    raise ValueError(f"Unsupported LLM_PROVIDER '{provider}'. Expected 'openai' or 'google'.")
