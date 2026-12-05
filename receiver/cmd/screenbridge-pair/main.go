package main

import (
	"context"
	"encoding/json"
	"io"
	"os"
	"time"
	"wyse-receiver/internal/shortpair"
)

func main() {
	var request struct{ Address, Code string }
	result := shortpair.Result{Error: "INVALID_REQUEST"}
	if json.NewDecoder(io.LimitReader(os.Stdin, 1024)).Decode(&request) == nil {
		ctx, cancel := context.WithTimeout(context.Background(), 16*time.Second)
		defer cancel()
		result = shortpair.Pair(ctx, request.Address, request.Code)
	}
	_ = json.NewEncoder(os.Stdout).Encode(result)
}
