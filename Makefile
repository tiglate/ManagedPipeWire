ACTIONS := build test format pack clean help

.DEFAULT_GOAL := help
.PHONY: $(ACTIONS)
export CONFIGURATION

$(ACTIONS):
	@./make.sh $@ $(ARGS)
