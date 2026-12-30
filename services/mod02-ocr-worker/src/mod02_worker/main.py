"""CLI entrypoint for MOD-02 Distributed OCR, Split & PDF/A-2b MRC Worker."""

from __future__ import annotations

import logging
import signal
import sys

from .config import WorkerSettings
from .control import ControlPlane
from .pipeline.metadata import MetadataExtractor
from .pipeline.mrc_pdfa import AdaptiveMrcPdfaBuilder
from .pipeline.ocr_engine import MultilingualOcrPipeline
from .pipeline.splitter import OnnxPageClassifier, ThreeTierDocumentSplitter
from .pipeline.verapdf import VeraPdfCliValidator
from .processor import BatchJobProcessor
from .storage import RustFsS3StorageClient
from .worker import RabbitMqWorker


def configure_logging() -> None:
    logging.basicConfig(
        level=logging.INFO,
        format="%(asctime)s [%(levelname)s] %(name)s - %(message)s",
        stream=sys.stdout,
    )


def main() -> None:
    configure_logging()
    logger = logging.getLogger("mod02_worker.main")
    settings = WorkerSettings()

    storage = RustFsS3StorageClient(settings)
    storage.ensure_buckets([settings.s3_bucket_raw, settings.s3_bucket_clean])

    ocr_pipeline = MultilingualOcrPipeline(models_dir=settings.models_dir)
    page_classifier = OnnxPageClassifier(settings.models_dir / "page_classifier.onnx")
    splitter = ThreeTierDocumentSplitter(
        low_confidence_threshold=settings.split_low_confidence_threshold,
        classifier_plugin=page_classifier if page_classifier.is_loaded else None,
    )
    metadata_extractor = MetadataExtractor()
    pdfa_builder = AdaptiveMrcPdfaBuilder(unicode_font_path=settings.unicode_font_path)
    pdfa_validator = VeraPdfCliValidator(
        cli_path=settings.verapdf_cli_path,
        profile=settings.verapdf_profile,
        timeout_sec=settings.verapdf_timeout_sec,
    )

    control = ControlPlane(
        settings=settings,
        verapdf_available=pdfa_validator.is_available(),
        onnx_models_loaded=ocr_pipeline.loaded_models,
    )
    processor = BatchJobProcessor(
        settings=settings,
        storage=storage,
        control=control,
        ocr_pipeline=ocr_pipeline,
        splitter=splitter,
        metadata_extractor=metadata_extractor,
        pdfa_builder=pdfa_builder,
        pdfa_validator=pdfa_validator,
    )
    worker = RabbitMqWorker(settings=settings, control=control, processor=processor)
    control.alert_publisher = worker

    def _handle_signal(signum: int, _frame: object) -> None:
        logger.info("Received signal %s; initiating graceful shutdown", signum)
        worker.stop()

    signal.signal(signal.SIGINT, _handle_signal)
    signal.signal(signal.SIGTERM, _handle_signal)

    logger.info(
        "Starting MOD-02 worker node_id=%s verapdf_available=%s onnx_models=%s",
        settings.node_id,
        pdfa_validator.is_available(),
        ocr_pipeline.loaded_models,
    )
    worker.run_forever()


if __name__ == "__main__":
    main()

