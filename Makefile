# SPDX-License-Identifier: MIT-0
.DEFAULT_GOAL := help
IMAGE ?= tifo-csharp:local
.PHONY: help setup run build fmt fmt-check lint test test-concurrency coverage security check docker-build docker-test clean
help: ## List developer commands.
	@awk 'BEGIN {FS=":.*## "}; /^[a-z-]+:.*## / {printf "%-18s %s\n", $$1, $$2}' $(MAKEFILE_LIST)
setup: ## Restore exact dependencies from the lockfiles.
	dotnet restore Service.slnx --locked-mode
run: build ## Start the service.
	dotnet run --project src/Service/Service.csproj --configuration Release --no-build
build: ## Compile the solution in Release mode with warnings as errors.
	dotnet build Service.slnx --configuration Release --no-restore
fmt: ## Apply formatting.
	dotnet format Service.slnx
fmt-check: ## Check formatting without writing files.
	dotnet format Service.slnx --verify-no-changes --no-restore
lint: ## Run Roslyn analyzers and compiler checks in Release mode.
	dotnet build Service.slnx --configuration Release --no-restore -warnaserror
test: build ## Run the test suite.
	dotnet test --solution Service.slnx --configuration Release --no-build
test-concurrency: build ## Test concurrent requests and graceful shutdown.
	dotnet test --solution Service.slnx --configuration Release --no-build -- --filter-method '*Concurrent*' --filter-method '*Shutdown*'
coverage: build ## Run tests and write Cobertura coverage output.
	rm -rf coverage
	mkdir -p coverage
	dotnet test --solution Service.slnx --configuration Release --no-build -- --coverage --coverage-output-format cobertura --coverage-output "$(CURDIR)/coverage/coverage.cobertura.xml"
security: ## Audit NuGet packages, source, workflows, and built image.
	mkdir -p target
	dotnet list Service.slnx package --vulnerable --include-transitive --no-restore | tee target/nuget-audit.txt
	! grep -q "has the following vulnerable packages" target/nuget-audit.txt
	./scripts/security repo
	$(MAKE) docker-build
	./scripts/security image "$(IMAGE)"
check: fmt-check lint coverage ## Run formatting, analyzers, build, tests, and coverage.
docker-build: ## Build the non-root chiseled runtime image.
	docker build --tag "$(IMAGE)" .
docker-test: ## Smoke-test the non-root, read-only container.
	./scripts/container-test "$(IMAGE)"
clean: ## Remove build, test, and coverage outputs.
	rm -rf src/Service/bin src/Service/obj tests/Service.Tests/bin tests/Service.Tests/obj coverage target TestResults
